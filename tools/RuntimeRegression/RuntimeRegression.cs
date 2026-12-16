using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Threading;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using ValheimOne.ActivityLog;
using ValheimOne.Configuration;
using ValheimOne.Infrastructure;
using ValheimOne.LiveMap;
using ValheimOne.Modules;
using ValheimOne.Networking;

namespace ValheimOne.RuntimeRegression;

// Test-only plugin. Never packaged with ValheimOne. Uses real game components and
// inventory serialization; the deterministic two-replica transport lets us deliver
// replies before data, duplicate replies, and ownership changes in controlled order.
[BepInPlugin("com.humangenome.valheimone.regression", "ValheimOne runtime regression", "1.0.0")]
[BepInDependency(ValheimOnePlugin.PluginGuid)]
public sealed class RuntimeRegression : BaseUnityPlugin
{
    private const long RemotePeer = 8877665511L;
    private static readonly HashSet<ZNetView> CapturedViews = new();
    private static readonly Queue<(long Target, string Name, byte[] Data)> Packets = new();
    private static bool _denyWard;
    private readonly List<GameObject> _objects = new();
    private Harmony? _harmony;
    private int _assertions;
    private bool _ran;
    private string _root = "";
    // The live event-stream check needs the running map, which starts on the main thread after these tests, so it
    // runs on its own thread and the result file is written once it is done.
    private readonly List<(bool Ok, string Name)> _liveResults = new();
    private Thread? _liveCheck;
    private volatile bool _liveDone;
    private bool _resultWritten;
    // The live checks run on their own thread; a step that touches game objects is handed to the main thread here and
    // runs at the start of the next frame (OnMainThread).
    private readonly object _mainWorkLock = new();
    private Action? _mainWork;
    private float _liveDeadline;

    private void Awake()
    {
        if (Environment.GetEnvironmentVariable("VALHEIMONE_RUNTIME_REGRESSION") != "1")
        {
            enabled = false;
            return;
        }
        _root = Path.Combine(Paths.ConfigPath, "runtime-regression");
        Directory.CreateDirectory(_root);
        _harmony = new Harmony("com.humangenome.valheimone.regression");
        _harmony.Patch(AccessTools.Method(typeof(ZNetView), "InvokeRPC",
            new[] { typeof(long), typeof(string), typeof(object[]) }),
            prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(CaptureRpc)));
        _harmony.Patch(AccessTools.Method(typeof(PrivateArea), "CheckAccess",
            new[] { typeof(Vector3), typeof(float), typeof(bool), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(CheckWard)));
        // VALHEIMONE_PLAYFAB_FAIL=N (crossplay runs only): the first N server logins fail with PlayFab's throttle error
        // before any network call, the way a burst of restarts makes them fail. Its own Harmony instance, because the
        // regression patches above are removed once the tests have run, before the retries are over.
        if (int.TryParse(Environment.GetEnvironmentVariable("VALHEIMONE_PLAYFAB_FAIL"), out int fail) && fail > 0)
        {
            _playFabFailures = fail;
            new Harmony("com.humangenome.valheimone.regression.playfab").Patch(
                AccessTools.Method(typeof(PlayFabAuthWithCustomID), "Login"),
                prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(ForcedThrottle)));
            Logger.LogInfo("REGRESSION the first " + fail + " PlayFab server logins will fail with a throttle error");
        }
    }

    private static int _playFabFailures;
    private static int _playFabForced;

    internal static object NewPlayFabError(string code, string message)
    {
        Type type = AccessTools.TypeByName("PlayFab.PlayFabError") ?? throw new InvalidOperationException("no PlayFabError type");
        object error = Activator.CreateInstance(type);
        FieldInfo codeField = AccessTools.Field(type, "Error");
        codeField.SetValue(error, Enum.Parse(codeField.FieldType, code));
        AccessTools.Field(type, "ErrorMessage").SetValue(error, message);
        AccessTools.Field(type, "HttpCode")?.SetValue(error, 429);
        return error;
    }

    private static bool ForcedThrottle()
    {
        if (_playFabForced >= _playFabFailures || PlayFabManager.instance == null) return true;
        _playFabForced++;
        Debug.Log("REGRESSION forcing PlayFab login failure " + _playFabForced + " of " + _playFabFailures);
        AccessTools.Method(typeof(PlayFabManager), "OnLoginFailure").Invoke(PlayFabManager.instance,
            new[] { NewPlayFabError("APIClientRequestRateLimitExceeded",
                "The client has exceeded the maximum API request rate and is being throttled") });
        return false;
    }

    private void Update()
    {
        if (_ran)
        {
            Action? work;
            lock (_mainWorkLock)
            {
                work = _mainWork;
                _mainWork = null;
            }

            work?.Invoke();
            PollLiveChecks();
            return;
        }

        if (ZNet.instance == null || !ZNet.instance.IsServer() ||
            ZNetScene.instance == null || ObjectDB.instance == null ||
            ObjectDB.instance.GetItemPrefab("Wood") == null || WorldGenerator.instance == null) return;
        _ran = true;
        Player? previous = Player.m_localPlayer;
        try
        {
            TestCrossplayLobbyCollision();
            TestBitmapStorage();
            TestWebFogCartography();
            TestMapExchange();
            TestChestTransfer();
            TestStations();
            TestProductionSettings();
            TestWeatherDamage();
            TestFoodDegradation();
            TestRegionLabels();
            TestMapStartSettings();
            TestMapBindRetry();
            TestMapLoopbackFallbackRetry();
            TestMapListenerDeathRebinds();
            TestQueryResponderSocketDeath();
            TestMapWaitingLine();
            TestValheimOneZeroData();
            TestDropsChestLoot();
            TestNetworkSendLimit();
            TestWorldData();
            TestEventStreamSlots();
            TestRelayKey();
            TestPlayFabRetryPolicy();
            TestServerCapRewrite();
            TestOverlaySkipsUnreadableValue();
            TestStatusSeed();
            TestWorldWalk();
            TestEntityWalk();
            TestObjectCensus();
            TestConsoleGate();
            TestStatsHistory();
            TestWorldSaveEvents();
            TestBossDefeated();
            TestRaidEventName();
            TestSaveWaitProof();
            TestDirectSaveWithoutConsole();
            TestWorldSaveSummary();
            TestActivityWriterRetries();
            TestActivityOpenFileWriteFailure();
            TestSettingsHandlerIsolation();
            TestHandshakeFindsEveryMethodFirst();
            TestSaveSkipReason();
            TestDiscordRateLimitAndGoneWebhook();
            TestWebPinEditorKeys();
            TestSharedActivityFilter();
            TestPlayerIdentity();
            TestNewWorldSeed();
            // Last: it edits valheimone.cfg on disk for the hot reload to pick up a frame later. A test after it that
            // sets any setting (NewWorldSeed clears itself) makes BepInEx rewrite the whole file from memory, which
            // would undo that edit before the reload reads it.
            TestSyncedSecrets();
            _liveDeadline = Time.realtimeSinceStartup + 420f;
            _liveCheck = new Thread(RunLiveEventStreamChecks) { IsBackground = true, Name = "vo-regression-events" };
            _liveCheck.Start();
        }
        catch (Exception exception)
        {
            WriteFailure(exception);
        }
        finally
        {
            Set(typeof(Player), "m_localPlayer", previous);
            _harmony?.UnpatchSelf();
            foreach (GameObject obj in _objects)
            {
                if (obj == null) continue;
                ZNetView? view = obj.GetComponent<ZNetView>();
                if (view != null && view.IsValid() && ZNetScene.instance != null)
                {
                    // A plain Unity Destroy leaves registered chest views in ZNetScene,
                    // which then dereferences a dead component during its next update.
                    ZNetScene.instance.Destroy(obj);
                }
                else
                {
                    Destroy(obj);
                }
            }
            CapturedViews.Clear();
        }
    }

    private void WriteFailure(Exception exception)
    {
        if (_resultWritten) return;
        _resultWritten = true;
        Logger.LogError("RUNTIME REGRESSION FAIL " + exception);
        File.WriteAllText(Path.Combine(_root, "result.txt"), "FAIL " + exception + "\n");
    }

    private void PollLiveChecks()
    {
        if (_resultWritten || _liveCheck == null) return;
        if (!_liveDone)
        {
            if (Time.realtimeSinceStartup > _liveDeadline)
                WriteFailure(new TimeoutException("the live event-stream check did not finish"));
            return;
        }

        try
        {
            lock (_liveResults)
            {
                Check(_liveResults.Count > 0, "the live event-stream check reported");
                foreach ((bool ok, string name) in _liveResults) Check(ok, name);
            }

            _resultWritten = true;
            string result = $"RUNTIME REGRESSION PASS assertions={_assertions} game={(global::Version.GetVersionString())}";
            Logger.LogInfo(result);
            File.WriteAllText(Path.Combine(_root, "result.txt"), result + "\n");
        }
        catch (Exception exception)
        {
            WriteFailure(exception);
        }
    }

    private static bool CaptureRpc(ZNetView __instance, long __0, string __1, object[] __2)
    {
        if (!CapturedViews.Contains(__instance) || !__1.StartsWith("VO_CraftChest", StringComparison.Ordinal))
            return true;
        Packets.Enqueue((__0, __1, ((ZPackage)__2[0]).GetArray()));
        return false;
    }

    private static bool CheckWard(ref bool __result)
    {
        if (!_denyWard) return true;
        __result = false;
        return false;
    }

    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _assertions++;
        Logger.LogInfo("REGRESSION " + name);
    }

    private static ZPlayFabMatchmaking? _lobbyFixture;
    private static int _regenerated;
    private static int _activated;

    private static bool CaptureRegeneration(ZPlayFabMatchmaking __instance)
    {
        if (!ReferenceEquals(__instance, _lobbyFixture)) return true;
        _regenerated++;
        return false;
    }

    private static bool CaptureActivation(ZPlayFabMatchmaking __instance)
    {
        if (!ReferenceEquals(__instance, _lobbyFixture)) return true;
        _activated++;
        return false;
    }

    private static object? ReadMember(object instance, string name) =>
        AccessTools.Field(instance.GetType(), name)?.GetValue(instance) ??
        AccessTools.Property(instance.GetType(), name)?.GetValue(instance);

    private static void WriteMember(object instance, string name, object? value)
    {
        FieldInfo? field = AccessTools.Field(instance.GetType(), name);
        if (field != null) field.SetValue(instance, value);
        else AccessTools.Property(instance.GetType(), name).SetValue(instance, value);
    }

    private void TestCrossplayLobbyCollision()
    {
        MethodInfo callback = AccessTools.Method(typeof(ZPlayFabMatchmaking), "OnCheckJoinCodeSuccess");
        MethodInfo prefix = AccessTools.Method(typeof(CrossplayLobbyCompatibility), "CheckJoinCodePrefix");
        var pluginHarmony = new Harmony(ValheimOnePlugin.PluginGuid);
        _lobbyFixture = (ZPlayFabMatchmaking)FormatterServices.GetUninitializedObject(typeof(ZPlayFabMatchmaking));
        FieldInfo serverDataField = AccessTools.Field(typeof(ZPlayFabMatchmaking), "m_serverData");
        object serverData = Activator.CreateInstance(serverDataField.FieldType, true);
        WriteMember(serverData, "serverName", "Regression lobby");
        serverDataField.SetValue(_lobbyFixture, serverData);
        // The join code must come from the OS random source, not the world-seeded Unity generator.
        MethodInfo generate = AccessTools.Method(typeof(ZPlayFabMatchmaking), "GenerateJoinCode");
        PropertyInfo joinCodeProperty = AccessTools.Property(typeof(ZPlayFabMatchmaking), "JoinCode");
        var drawn = new System.Collections.Generic.HashSet<string>();
        for (int i = 0; i < 3; i++)
        {
            generate.Invoke(_lobbyFixture, null);
            string code = (string)joinCodeProperty.GetValue(null);
            Check(code.Length == 6 && code.All(char.IsDigit), "join code draw " + i + " is six digits");
            Check((string)ReadMember(serverData, "joinCode")! == code, "join code draw " + i + " lands in the server data");
            drawn.Add(code);
        }
        Check(drawn.Count > 1, "join code draws are not a fixed sequence");
        Check(CrossplayLobbyCompatibility.RandomJoinCode().Length == 6, "random join code helper pads to six digits");

        object result = Activator.CreateInstance(callback.GetParameters()[0].ParameterType);
        PropertyInfo? listProperty = AccessTools.Property(result.GetType(), "Lobbies");
        Type listType = listProperty?.PropertyType ?? AccessTools.Field(result.GetType(), "Lobbies").FieldType;
        var lobbies = (IList)Activator.CreateInstance(listType);
        Type lobbyType = listType.GetGenericArguments()[0];
        object ownerless = Activator.CreateInstance(lobbyType);
        lobbies.Add(ownerless);
        WriteMember(result, "Lobbies", lobbies);

        // Reproduce the exact vanilla callback failure before the guard is installed.
        pluginHarmony.Unpatch(callback, prefix);
        bool reproduced = false;
        try { callback.Invoke(_lobbyFixture, new[] { result }); }
        catch (TargetInvocationException exception) { reproduced = exception.InnerException is NullReferenceException; }
        finally { CrossplayLobbyCompatibility.Apply(pluginHarmony); }
        Check(reproduced, "vanilla join-code callback throws for one ownerless lobby");

        _harmony!.Patch(AccessTools.Method(typeof(ZPlayFabMatchmaking), "RegenerateLobbyJoinCode"),
            prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(CaptureRegeneration)));
        _harmony.Patch(AccessTools.Method(typeof(ZPlayFabMatchmaking), "ActivateSession"),
            prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(CaptureActivation)));
        _regenerated = _activated = 0;
        callback.Invoke(_lobbyFixture, new[] { result });
        Check(_regenerated == 1 && _activated == 0, "ownerless lobby takes native join-code regeneration");
        Check(ReadMember(_lobbyFixture, "m_state")!.ToString() == "RegenerateJoinCode", "native collision state transition retained");
        Check(ReferenceEquals(ReadMember(result, "Lobbies"), lobbies) && lobbies.Count == 1 && ReadMember(ownerless, "Owner") == null,
            "ownerless provider response remains unchanged");
        lobbies.Add(Activator.CreateInstance(lobbyType));
        callback.Invoke(_lobbyFixture, new[] { result });
        Check(_regenerated == 2, "multiple lobby collisions retain native regeneration");
        lobbies.Clear();
        WriteMember(_lobbyFixture, "m_retries", 10);
        callback.Invoke(_lobbyFixture, new[] { result });
        Check((int)ReadMember(_lobbyFixture, "m_retries")! == 9 && (float)ReadMember(_lobbyFixture, "m_retryIn")! == 1f,
            "empty lobby index retains native bounded retry");

        object manager = AccessTools.Property(typeof(PlayFabManager), "instance").GetValue(null);
        PropertyInfo entityProperty = AccessTools.Property(typeof(PlayFabManager), "Entity");
        object? savedEntity = entityProperty.GetValue(manager);
        try
        {
            object localEntity = Activator.CreateInstance(entityProperty.PropertyType);
            WriteMember(localEntity, "Id", "regression-local");
            WriteMember(localEntity, "Type", "title_player_account");
            entityProperty.SetValue(manager, localEntity);
            Type ownerType = AccessTools.Property(lobbyType, "Owner")?.PropertyType ?? AccessTools.Field(lobbyType, "Owner").FieldType;
            object owner = Activator.CreateInstance(ownerType);
            WriteMember(owner, "Id", "regression-local");
            WriteMember(ownerless, "Owner", owner);
            lobbies.Add(ownerless);
            callback.Invoke(_lobbyFixture, new[] { result });
            Check(_activated == 1 && _regenerated == 2, "unique own lobby still activates normally");
            WriteMember(owner, "Id", "regression-other");
            callback.Invoke(_lobbyFixture, new[] { result });
            Check(_activated == 1 && _regenerated == 3, "foreign owned lobby retains native collision handling");
        }
        finally
        {
            entityProperty.SetValue(manager, savedEntity);
            _lobbyFixture = null;
        }
    }

    private void TestBitmapStorage()
    {
        foreach (object storage in new object[] { new bool[64], new BitArray(64) })
        {
            Check(ExplorationBitmap.TryWrap(storage, out ExplorationBitmap map), "accept " + storage.GetType().Name);
            map[0] = true; map[7] = true; map[63] = true;
            var copy = new bool[64];
            map.CopyTo(copy);
            Check(copy[0] && copy[7] && copy[63] && !copy[8], "bitmap endpoints and copy");
            Check(storage is bool[] array ? array[63] : ((BitArray)storage)[63], "write through to native storage");
            var sent = new bool[64];
            var encoded = (List<ExploredMapRange[]>)Call(typeof(MapSharingModule), "EncodeRanges", map, sent, 8)!;
            Check(encoded.Count == 1 && encoded[0].Length == 3 && sent[63], "encode row boundaries and sent bits");
            Check(((List<ExploredMapRange[]>)Call(typeof(MapSharingModule), "EncodeRanges", map, sent, 8)!).Count == 0,
                "incremental exchange does not echo sent pixels");
        }
        Check(!ExplorationBitmap.TryWrap(null, out _) && !ExplorationBitmap.TryWrap(new byte[64], out _),
            "unsupported storage fails closed");
    }

    private MapSharingModule MapModule(string name, string store)
    {
        string config = Path.Combine(_root, name + ".cfg");
        File.WriteAllText(config, "[MapSharing]\nEnabled = true\nSharedExploration = true\nExplorationSyncSeconds = 10\n");
        var settings = new ValheimOneConfig(config);
        var module = new MapSharingModule(settings.Features, new ModLogger(Logger));
        Set(module, "_storageDirectory", store);
        return module;
    }

    private Minimap Minimap(int first, int second)
    {
        var obj = new GameObject("regression-minimap");
        obj.SetActive(false);
        _objects.Add(obj);
        Minimap map = obj.AddComponent<Minimap>();
        map.m_textureSize = 8;
        FieldInfo field = AccessTools.Field(typeof(Minimap), "m_explored");
        object explored = field.FieldType == typeof(BitArray) ? new BitArray(64) : new bool[64];
        field.SetValue(map, explored);
        ExplorationBitmap.TryWrap(explored, out ExplorationBitmap bitmap);
        bitmap[first] = bitmap[second] = true;
        var fog = new Texture2D(8, 8, TextureFormat.RGBA32, false);
        var colors = new Color32[64];
        for (int i = 0; i < colors.Length; i++) colors[i] = new Color32(255, 77, 99, 255);
        fog.SetPixels32(colors); fog.Apply();
        Set(map, "m_fogTexture", fog);
        return map;
    }

    private static ZPackage MapPacket(int transfer, params int[] pixels)
    {
        var package = new ZPackage();
        package.Write(transfer); package.Write(1); package.Write(0); package.Write(8); package.Write(pixels.Length);
        foreach (int pixel in pixels) { package.Write(pixel % 8); package.Write(pixel % 8); package.Write(pixel / 8); }
        return new ZPackage(package.GetArray());
    }

    private void TestWebFogCartography()
    {
        Assembly assembly = typeof(ValheimOnePlugin).Assembly;
        Type fogType = assembly.GetType("ValheimOne.LiveMap.FogTracker", true)!;
        Type readerType = assembly.GetType("ValheimOne.LiveMap.MapTableReader", true)!;
        string directory = Path.Combine(_root, "web-fog");
        var log = new ModLogger(Logger);
        object fog = Activator.CreateInstance(fogType, directory, log)!;
        object reader = Activator.CreateInstance(readerType, fog, log)!;
        object Snapshot(object tracker) => AccessTools.Property(fogType, "Snapshot").GetValue(tracker, null)!;
        bool Explored(object tracker, float x, float z) => (bool)Call(fogType, "IsExplored", Snapshot(tracker), x, z)!;
        try
        {
            Check((float)AccessTools.Field(fogType, "WorldSpan").GetRawConstantValue() == 24576f,
                "web fog retains its canonical world-space extent");
            Check((bool)Call(fog, "Stamp", 3000f, -3000f)!, "off-center player trail is recorded");
            Call(fog, "MarkChanged");
            Call(fog, "PublishPending", true);
            Check(Explored(fog, 3000f, -3000f) && !Explored(fog, 6000f, -6000f),
                "trail data is at the real position, not the doubled display position");

            // Shared-map version 3 still writes one boolean byte per native 2048-square
            // minimap cell in Valheim 1.0, including when storage is a BitArray.
            var cells = new byte[2048 * 2048];
            cells[970 * 2048 + 1142] = 1;
            cells[1410 * 2048 + 514] = 1;
            var package = new ZPackage();
            package.Write(3);
            package.Write(cells);
            package.Write(1);
            package.Write(42L);
            package.Write("Survey");
            package.Write(new Vector3(1416f, 0f, -648f));
            package.Write(0);
            package.Write(false);
            package.Write("Fixture");
            object parsed = Call(reader, "ParseTable", global::Utils.Compress(package.GetArray()))!;
            var mask = (byte[])AccessTools.Property(parsed.GetType(), "ExploredMask").GetValue(parsed, null)!;
            Check(mask.Length == 512 * 512 && mask[269 * 512 + 285] != 0 && mask[159 * 512 + 128] != 0,
                "native compressed cartography data preserves off-center explored cells");
            var pins = (Array)AccessTools.Property(parsed.GetType(), "Pins").GetValue(parsed, null)!;
            Check(pins.Length == 1, "cartography pin framing survives the exploration bitmap");
            Call(fog, "OrExternalMask", mask);
            Call(fog, "PublishPending", true);
            Check(Explored(fog, 1416f, -648f) && Explored(fog, -6120f, 4632f) && Explored(fog, 3000f, -3000f),
                "cartography data and new trails merge without moving or losing either");
            Check(!Explored(fog, 2832f, -1296f), "unvisited doubled cartography position stays covered");
            Call(fog, "Stop");
            object restored = Activator.CreateInstance(fogType, directory, log)!;
            try { Check(Explored(restored, 1416f, -648f) && Explored(restored, 3000f, -3000f),
                "existing fog cache preserves cartography and trails after reload"); }
            finally { Call(restored, "Stop"); }
        }
        finally { Call(fog, "Stop"); }
    }

    private void TestMapExchange()
    {
        string store = Path.Combine(_root, "map-union-" + Guid.NewGuid().ToString("N"));
        MapSharingModule server = MapModule("server", store);
        MapSharingModule a = MapModule("client-a", Path.Combine(_root, "map-a"));
        MapSharingModule b = MapModule("client-b", Path.Combine(_root, "map-b"));
        Minimap ma = Minimap(0, 9), mb = Minimap(37, 63);
        Call(a, "BeginClientMap", ma); Call(b, "BeginClientMap", mb);
        Check(Get(a, "_clientSent") is bool[] && Get(b, "_clientSent") is bool[], "enabled native minimap initializes both peers");
        Call(server, "HandleMap", RemotePeer, MapPacket(1, 0, 9));
        Check(Get(server, "_serverUnion") == null, "unhandshaken map sender rejected");
        ((IVersionHandshakeExtension)server).OnPeerCompatible(RemotePeer);
        ((IVersionHandshakeExtension)server).OnPeerCompatible(RemotePeer + 1);
        Call(server, "HandleMap", RemotePeer, MapPacket(1, 0, 9));
        Call(server, "HandleMap", RemotePeer + 1, MapPacket(2, 37, 63));
        bool[] union = (bool[])Get(server, "_serverUnion")!;
        Check(union[0] && union[9] && union[37] && union[63] && !union[10], "server merges two explored regions only");
        Call(a, "HandleIncomingChunk", RemotePeer, MapPacket(3, 0, 9, 37, 63), false);
        Call(b, "HandleIncomingChunk", RemotePeer, MapPacket(4, 0, 9, 37, 63), false);
        foreach (Minimap map in new[] { ma, mb })
        {
            Check(GameCompat.TryGetExploredMap(map, out ExplorationBitmap bitmap) && bitmap[0] && bitmap[9] && bitmap[37] && bitmap[63],
                "received exploration reaches actual minimap storage");
            Color32[] colors = ((Texture2D)Get(map, "m_fogTexture")!).GetPixels32();
            Check(colors[37].r == 0 && colors[37].g == 77 && colors[10].r == 255,
                "fog clears explored pixels and preserves unknown fog and other channel");
        }
        Set(server, "_nextPersistenceAt", 0f);
        Call(server, "PumpServer", ZNet.instance, ZRoutedRpc.instance, new[] { RemotePeer, RemotePeer + 1 });
        Check(Directory.GetFiles(store, "*_mapSync.bin").Length == 1, "shared exploration persisted to disk");
        MapSharingModule reload = MapModule("server-reload", store);
        Call(reload, "EnsureServerWorld", ZNet.instance, 8);
        bool[] restored = (bool[])Get(reload, "_serverUnion")!;
        Check(restored[0] && restored[9] && restored[37] && restored[63] && !restored[10], "server restart restores exploration union");
        Call(server, "HandleMap", RemotePeer, MapPacket(5, 10));
        Check(((bool[])Get(server, "_serverUnion")!)[10], "later exploration delta is merged");
        Set(ma, "m_explored", AccessTools.Field(typeof(Minimap), "m_explored").FieldType == typeof(BitArray)
            ? (object)new BitArray(1) : new bool[1]);
        Check(!(bool)Call(a, "ApplyClientRanges", 8, new[] { new ExploredMapRange(0, 7, 7) })!,
            "changed minimap dimensions reject writes");
    }

    private Player NewPlayer(Vector3 position)
    {
        var obj = new GameObject("regression-player");
        obj.SetActive(false);
        obj.transform.position = position;
        _objects.Add(obj);
        ZNetView view = obj.AddComponent<ZNetView>();
        ZDO zdo = ZDOMan.instance.CreateNewZDO(position, 0);
        Set(view, "m_zdo", zdo);
        Player player = obj.AddComponent<Player>();
        Set(player, "m_nview", view);
        Set(player, "m_inventory", new Inventory("regression-player", null, 8, 4));
        zdo.Set(ZDOVars.s_playerID, 123456L);
        Set(typeof(Player), "m_localPlayer", player);
        return player;
    }

    private Container NewChest(Vector3 position, int wood)
    {
        GameObject obj = Instantiate(ZNetScene.instance.GetPrefab("piece_chest_wood"), position, Quaternion.identity);
        _objects.Add(obj);
        Container container = obj.GetComponent<Container>();
        container.m_checkGuardStone = false;
        container.GetInventory().RemoveAll();
        container.GetInventory().AddItem(ObjectDB.instance.GetItemPrefab("Wood"), wood);
        CapturedViews.Add(ChestScanner.GetNetworkView(container)!);
        return container;
    }

    private void TestChestTransfer()
    {
        Vector3 position = new Vector3(0, 600, 0);
        Player player = NewPlayer(position);
        Container authority = NewChest(position + Vector3.right, 10);
        Container replica = NewChest(position + Vector3.left, 3);
        Container local = NewChest(position + Vector3.forward, 2);
        ZNetView authorityView = ChestScanner.GetNetworkView(authority)!;
        ZNetView replicaView = ChestScanner.GetNetworkView(replica)!;
        ZDO ownerZdo = authorityView.GetZDO(), clientZdo = replicaView.GetZDO();
        long owner = ZDOMan.GetSessionID();
        clientZdo.SetOwner(owner);
        SetProperty(clientZdo, "Owner", false); // This object represents the other process's replica.
        var preview = new ChestScanner(includeRemote: true);
        var automation = new ChestScanner();
        Check(Contains(preview.GetInventories(player, 20, false, 1), replica.GetInventory()), "remote-owned chest appears in preview");
        Check(!Contains(automation.GetInventories(player, 20, false, 1), replica.GetInventory()), "default scanner retains owned-only inventory access");
        Set(replica, "m_inUse", true);
        Check(!Contains(preview.GetInventories(player, 20, false, 1), replica.GetInventory()), "open chest excluded");
        Set(replica, "m_inUse", false);
        clientZdo.Set(ZDOVars.s_inUse, 1);
        Check(!Contains(preview.GetInventories(player, 20, false, 1), replica.GetInventory()), "remote in-use flag excluded");
        clientZdo.Set(ZDOVars.s_inUse, 0);
        replica.m_privacy = Container.PrivacySetting.Group;
        Check(!Contains(preview.GetInventories(player, 20, true, 1), replica.GetInventory()), "privacy applies even with ward bypass");
        replica.m_privacy = Container.PrivacySetting.Public;
        replica.m_checkGuardStone = true;
        _denyWard = true;
        Check(!Contains(preview.GetInventories(player, 20, false, 1), replica.GetInventory()), "ward denial excludes chest");
        Check(Contains(preview.GetInventories(player, 20, true, 1), replica.GetInventory()), "explicit ward bypass permits otherwise public chest");
        _denyWard = false;
        replica.m_checkGuardStone = false;

        // Make the authority revision newer than the replica, with unchanged inventory.
        for (int i = 0; i < 20; i++) ownerZdo.Set("regression_revision", i);
        Check(ChestOwnership.Prepare(replica, player) == ChestOwnership.Result.Pending, "foreign ownership does not authorize immediate consumption");
        var request = Packets.Dequeue();
        Check(request.Target == owner && request.Name == "VO_CraftChestRequest", "request sent to current owner");
        Call(typeof(ChestOwnership), "HandleRequest", authority, RemotePeer, new ZPackage(request.Data));
        var reply = Packets.Dequeue();
        Check(reply.Target == RemotePeer && !authorityView.IsOwner(), "only owner grants handoff and relinquishes ownership");
        Call(typeof(ChestOwnership), "HandleReply", replica, owner + 1, new ZPackage(reply.Data));
        Check(ChestOwnership.Prepare(replica, player) == ChestOwnership.Result.Pending, "spoofed grant ignored");
        Call(typeof(ChestOwnership), "HandleReply", replica, owner, new ZPackage(reply.Data));
        Check(ChestOwnership.Prepare(replica, player) == ChestOwnership.Result.Pending, "grant before ownership update stays pending");
        SetProperty(clientZdo, "Owner", true);
        clientZdo.OwnerRevision = ownerZdo.OwnerRevision;
        Check(ChestOwnership.Prepare(replica, player) == ChestOwnership.Result.Pending, "ownership before inventory update stays pending");
        CopyItems(ownerZdo, clientZdo);
        clientZdo.DataRevision = ownerZdo.DataRevision;
        Check(ChestOwnership.Prepare(replica, player) == ChestOwnership.Result.Ready, "grant plus exact ownership and current data authorize use");
        Check(replica.GetInventory().CountItems("$item_wood") == 10, "handoff loads authoritative inventory rather than stale preview");

        // Exclude the authority replica from the player's physical scan now that transfer completed.
        authority.transform.position = position + Vector3.right * 100;
        player.GetInventory().AddItem(ObjectDB.instance.GetItemPrefab("Wood"), 2);
        CraftFromChestModule module = (CraftFromChestModule)Get(typeof(CraftFromChestModule), "_active")!;
        var requirement = new Piece.Requirement { m_resItem = ObjectDB.instance.GetItemPrefab("Wood").GetComponent<ItemDrop>(), m_amount = 5 };
        var requirements = new[] { requirement };
        Check((ChestOwnership.Result)Call(module, "PrepareResources", player, requirements, 0, 1)! == ChestOwnership.Result.Ready,
            "craft preflight succeeds after remote chest handoff");
        int before = player.GetInventory().CountItems("$item_wood") + replica.GetInventory().CountItems("$item_wood") + local.GetInventory().CountItems("$item_wood");
        player.ConsumeResources(requirements, 0);
        int after = player.GetInventory().CountItems("$item_wood") + replica.GetInventory().CountItems("$item_wood") + local.GetInventory().CountItems("$item_wood");
        Check(before - after == 5 && player.GetInventory().CountItems("$item_wood") == 0,
            "native consumption removes exact cost and uses backpack first");
        CopyItems(clientZdo, ownerZdo);
        ownerZdo.DataRevision++;
        ChestScanner.RefreshInventory(authority);
        Check(authority.GetInventory().CountItems("$item_wood") == replica.GetInventory().CountItems("$item_wood"),
            "saved consumption replicates back to previous owner");

        FieldInfo? upgraderField = AccessTools.Field(typeof(Piece.Requirement), "m_upgraderResource");
        if (upgraderField != null)
        {
            var upgradeOnly = new Piece.Requirement { m_resItem = requirement.m_resItem, m_amount = 100 };
            upgraderField.SetValue(upgradeOnly, true);
            var normal = new Piece.Requirement { m_resItem = requirement.m_resItem, m_amount = 3 };
            Check((ChestOwnership.Result)Call(module, "PrepareResources", player, new[] { normal, upgradeOnly }, 1, 1)! == ChestOwnership.Result.Ready,
                "normal crafting excludes upgrader-only ingredients");
            int total = replica.GetInventory().CountItems("$item_wood") + local.GetInventory().CountItems("$item_wood");
            player.ConsumeResources(new[] { normal, upgradeOnly }, 1);
            Check(total - replica.GetInventory().CountItems("$item_wood") - local.GetInventory().CountItems("$item_wood") == 3,
                "normal recipe removes only its actual cost on 1.0");
        }
        SetProperty(clientZdo, "Owner", false);
        clientZdo.SetOwner(RemotePeer + 5);
        Check(ChestOwnership.Prepare(replica, player) == ChestOwnership.Result.Pending, "ownership loss requires a new grant");
        int count = replica.GetInventory().CountItems("$item_wood");
        Call(typeof(ChestOwnership), "HandleReply", replica, owner, new ZPackage(reply.Data));
        Check(ChestOwnership.Prepare(replica, player) == ChestOwnership.Result.Pending && replica.GetInventory().CountItems("$item_wood") == count,
            "old grant cannot authorize new transfer or remove items");
        local.GetInventory().RemoveAll();
        requirement.m_amount = 1;
        var recipe = ScriptableObject.CreateInstance<Recipe>();
        recipe.m_resources = requirements;
        recipe.m_item = ObjectDB.instance.GetItemPrefab("Hammer").GetComponent<ItemDrop>();
        var guiObject = new GameObject("regression-crafting-gui");
        guiObject.SetActive(false);
        _objects.Add(guiObject);
        InventoryGui gui = guiObject.AddComponent<InventoryGui>();
        Set(gui, "m_craftRecipe", recipe);
        Call(gui, "DoCrafting", player);
        Check(player.GetInventory().CountItems(recipe.m_item.m_itemData.m_shared.m_name) == 0,
            "pending transfer cannot create crafted output");
        object[] uiArgs = { player, 0.25f, recipe, null!, false, 1, 0.5f };
        bool updateUi = (bool)Call(typeof(CraftFromChestModule), "UpdateRecipePrefix", uiArgs)!;
        Check(updateUi && (float)uiArgs[1] == 0f && (float)uiArgs[6] == 0.5f,
            "pending transfer freezes craft clock while preserving normal progress and cancel controls");
        uiArgs[1] = 0.25f; uiArgs[6] = -1f;
        Call(typeof(CraftFromChestModule), "UpdateRecipePrefix", uiArgs);
        Check((float)uiArgs[6] == -1f && (float)Get(module, "_craftWaitStarted")! < 0f,
            "cancelled craft remains cancelled");

        var ghostObject = new GameObject("regression-build-preview");
        ghostObject.SetActive(false);
        ghostObject.transform.position = position;
        _objects.Add(ghostObject);
        Piece piece = ghostObject.AddComponent<Piece>();
        piece.m_resources = requirements;
        Set(player, "m_placementGhost", ghostObject);
        Set(player, "m_placePressedTime", -9999f);
        Check(!player.TryPlacePiece(piece), "pending transfer prevents native building placement");
        Check((float)Get(player, "m_placePressedTime")! == -9999f, "pending placement never schedules a delayed build input");
        ghostObject.transform.position += Vector3.right;
        Check(!player.TryPlacePiece(piece) && (float)Get(player, "m_placePressedTime")! == -9999f,
            "moving the build preview cannot trigger delayed placement");

        ownerZdo.SetOwner(owner);
        Set(authority, "m_inUse", true);
        Packets.Clear();
        var busyRequest = new ZPackage(); busyRequest.Write(778); busyRequest.Write(player.GetPlayerID());
        Call(typeof(ChestOwnership), "HandleRequest", authority, RemotePeer, new ZPackage(busyRequest.GetArray()));
        var busyReply = new ZPackage(Packets.Dequeue().Data);
        Check(busyReply.ReadInt() == 778 && !busyReply.ReadBool() && authorityView.IsOwner(),
            "owner refuses open chest without handing it away");
        Set(authority, "m_inUse", false);
        Packets.Clear();
    }

    private GameObject NewStation(string name, Vector3 position)
    {
        GameObject prefab = ZNetScene.instance.GetPrefab(name);
        Check(prefab != null, "native station prefab exists: " + name);
        GameObject obj = Instantiate(prefab, position, Quaternion.identity)!;
        _objects.Add(obj);
        return obj;
    }

    private void TestStations()
    {
        Vector3 position = new Vector3(500, 600, 500);
        Player player = NewPlayer(position);
        Container chest = NewChest(position, 8);
        chest.GetInventory().AddItem(ObjectDB.instance.GetItemPrefab("Coal"), 8);
        chest.GetInventory().AddItem(ObjectDB.instance.GetItemPrefab("CopperOre"), 8);
        chest.GetInventory().AddItem(ObjectDB.instance.GetItemPrefab("RawMeat"), 8);
        var scanner = new ChestScanner(includeRemote: true);
        IReadOnlyList<Inventory> inventories = scanner.GetInventories(player, 20, false, 1);
        Smelter smelter = NewStation("smelter", position + Vector3.right * 2).GetComponent<Smelter>();
        ZNetView view = smelter.GetComponent<ZNetView>();
        Check(smelter.m_secPerProduct == 5f && smelter.m_maxOre == 12 && smelter.m_maxFuel == 12,
            "production overrides applied on native smelter Awake");

        int coal = chest.GetInventory().CountItems("$item_coal");
        Call(typeof(StationAutomationModule), "TryAddSmelterFuel", smelter, view, inventories, scanner, player);
        Check((float)Call(smelter, "GetFuel")! == 1f && chest.GetInventory().CountItems("$item_coal") == coal - 1,
            "native smelter fuel RPC consumes and adds exactly one fuel");
        ItemDrop.ItemData ore = chest.GetInventory().GetItem("$item_copperore");
        FieldInfo cheated = AccessTools.Field(typeof(ItemDrop.ItemData), "m_cheated");
        cheated?.SetValue(ore, true);
        int ores = chest.GetInventory().CountItems("$item_copperore");
        Call(typeof(StationAutomationModule), "TryAddSmelterOre", smelter, view, inventories, scanner, player);
        Check((int)Call(smelter, "GetQueueSize")! == 1 && chest.GetInventory().CountItems("$item_copperore") == ores - 1,
            "native ore RPC receives full payload and queues consumed input");
        Check(view.GetZDO().GetBool(ZDOVars.s_cheatedQueued), "smelter RPC preserves the source item's cheated flag");
        ItemDrop.ItemData invalid = ore.Clone(); invalid.m_dropPrefab = null;
        Check(!GameCompat.TryGetSmelterItemArguments(invalid, out _), "invalid station input cannot build a consumable RPC payload");

        // Advance only this station's native accumulator, then observe a real product.
        var existingDrops = new HashSet<ItemDrop>(UnityEngine.Object.FindObjectsByType<ItemDrop>(FindObjectsSortMode.None));
        view.GetZDO().Set(ZDOVars.s_fuel, 10f);
        Call(smelter, "SetAccumulator", 5f);
        Call(smelter, "UpdateSmelter");
        int copper = 0;
        foreach (ItemDrop drop in UnityEngine.Object.FindObjectsByType<ItemDrop>(FindObjectsSortMode.None))
        {
            if (existingDrops.Contains(drop)) continue;
            _objects.Add(drop.gameObject);
            if (drop.m_itemData.m_shared.m_name == "$item_copper") copper += drop.m_itemData.m_stack;
        }
        Check(copper == 1, "native production loop turns the queued ore into one copper output");

        Smelter kiln = NewStation("charcoal_kiln", position + Vector3.back * 3).GetComponent<Smelter>();
        ZNetView kilnView = kiln.GetComponent<ZNetView>();
        int wood = chest.GetInventory().CountItems("$item_wood");
        Call(typeof(StationAutomationModule), "TryAddSmelterOre", kiln, kilnView, inventories, scanner, player);
        Check((int)Call(kiln, "GetQueueSize")! == 1 && chest.GetInventory().CountItems("$item_wood") == wood - 1,
            "native kiln queue receives the wood taken from its chest");

        CookingStation cooking = NewStation("piece_cookingstation", position + Vector3.left * 3).GetComponent<CookingStation>();
        ZNetView cookingView = cooking.GetComponent<ZNetView>();
        string rawName = ObjectDB.instance.GetItemPrefab("RawMeat").GetComponent<ItemDrop>().m_itemData.m_shared.m_name;
        ItemDrop.ItemData raw = chest.GetInventory().GetItem(rawName);
        Check(raw != null, "native raw-meat input is present");
        cheated?.SetValue(raw, true);
        int rawCount = raw!.m_stack;
        Call(typeof(CookingStationModule), "TryConsumeAndInvokeRaw", cooking, cookingView, inventories, scanner, player);
        Check(cookingView.GetZDO().GetString("slot0") == "RawMeat" &&
            chest.GetInventory().CountItems(rawName) == rawCount - 1,
            "native cooking RPC puts the consumed raw food into a cooking slot");
        Check(cookingView.GetZDO().GetBool(ZDOVars.s_cheatedQueued), "cooking RPC preserves the source item's cheated flag");

        Set(chest, "m_inUse", true);
        ores = chest.GetInventory().CountItems("$item_copperore");
        int queued = (int)Call(smelter, "GetQueueSize")!;
        Call(typeof(StationAutomationModule), "TryAddSmelterOre", smelter, view, inventories, scanner, player);
        Check(chest.GetInventory().CountItems("$item_copperore") == ores && (int)Call(smelter, "GetQueueSize")! == queued,
            "automation rechecks busy chests before removing an item");
        Set(chest, "m_inUse", false);

        ZDO chestZdo = ChestScanner.GetNetworkView(chest)!.GetZDO();
        chestZdo.SetOwner(RemotePeer + 10);
        ores = chest.GetInventory().CountItems("$item_copperore");
        Call(typeof(StationAutomationModule), "TryAddSmelterOre", smelter, view, inventories, scanner, player);
        Check(chest.GetInventory().CountItems("$item_copperore") == ores && (int)Call(smelter, "GetQueueSize")! == queued,
            "automation waits for foreign chest ownership without consuming input");
        Check(Packets.Count > 0, "automation requests a safe chest handoff");
        Packets.Clear();
    }

    private void TestProductionSettings()
    {
        var settings = new ValheimOneConfig(Path.Combine(_root, "production-overlay.cfg"));
        var module = new ProductionSpeedsModule(settings.Features, new ModLogger(Logger));
        object? previous = Get(typeof(ProductionSpeedsModule), "_active");
        var stations = new List<(Smelter Station, float Seconds, int Queue)>();
        string[] prefabs = { "smelter", "blastfurnace", "charcoal_kiln", "windmill", "piece_spinningwheel", "eitrrefinery" };
        string[] prefixes = { "Smelter", "Furnace", "Kiln", "Windmill", "SpinningWheel", "EitrRefinery" };
        try
        {
            Set(typeof(ProductionSpeedsModule), "_active", module);
            for (int i = 0; i < prefabs.Length; i++)
            {
                Smelter station = NewStation(prefabs[i], new Vector3(700 + i * 5, 600, 700)).GetComponent<Smelter>();
                stations.Add((station, station.m_secPerProduct, station.m_maxOre));
            }
            string overlay = "[ProductionSpeeds] / Enabled=true\n";
            foreach (string prefix in prefixes)
                overlay += "[ProductionSpeeds] / " + prefix + "ProductionSeconds=7\n" +
                    "[ProductionSpeeds] / " + prefix + "MaxQueue=13\n";
            Check(settings.ApplyOverlay(overlay) == 13, "all six station production settings arrive through the synced overlay");
            foreach (var row in stations)
                Check(row.Station.m_secPerProduct == 7 && row.Station.m_maxOre == 13,
                    "live production settings apply to " + row.Station.name);
            settings.ClearOverlay();
            foreach (var row in stations)
                Check(row.Station.m_secPerProduct == row.Seconds && row.Station.m_maxOre == row.Queue,
                    "disabling production overrides restores " + row.Station.name);
        }
        finally { Set(typeof(ProductionSpeedsModule), "_active", previous); }
    }

    private void TestWeatherDamage()
    {
        var settings = new ValheimOneConfig(Path.Combine(_root, "structural-overlay.cfg"));
        var module = new StructuralIntegrityModule(settings.Features);
        object? previous = Get(typeof(StructuralIntegrityModule), "_active");
        try
        {
            Set(typeof(StructuralIntegrityModule), "_active", module);
            WearNTear wall = NewStation("woodwall", new Vector3(760, 600, 700)).GetComponent<WearNTear>()!;
            Check(wall.m_noRoofWear, "a native wood wall wears without a roof by default");
            Check(settings.ApplyOverlay("[StructuralIntegrity] / Enabled=true\n[StructuralIntegrity] / NoWeatherDamage=true\n") == 2,
                "no weather damage arrives through the synced overlay");
            Check(!wall.m_noRoofWear, "no weather damage switches the wall's rain and water wear off");
            Check(settings.ApplyOverlay("[StructuralIntegrity] / Enabled=true\n[StructuralIntegrity] / NoWeatherDamage=false\n") == 2,
                "no weather damage can be switched back off live");
            Check(wall.m_noRoofWear, "switching no weather damage off restores the wall's own wear flag");
            settings.ClearOverlay();
            Check(wall.m_noRoofWear, "disabling structural integrity leaves the wall on its own wear flag");
        }
        finally { Set(typeof(StructuralIntegrityModule), "_active", previous); }
    }

    private void TestFoodDegradation()
    {
        var settings = new ValheimOneConfig(Path.Combine(_root, "food-overlay.cfg"));
        var module = new FoodDurationModule(settings.Features);
        object? previous = Get(typeof(FoodDurationModule), "_active");
        try
        {
            Set(typeof(FoodDurationModule), "_active", module);
            Player player = NewPlayer(new Vector3(800, 600, 800));
            player.SetSeenTutorial("eitr");
            var food = new Player.Food
            {
                m_item = ObjectDB.instance.GetItemPrefab("CookedMeat").GetComponent<ItemDrop>().m_itemData.Clone(),
                m_time = 50f,
            };
            // Keep the native edible item private to the fixture and exercise all
            // three benefits through the game's real UpdateFood/SetMax methods.
            food.m_item.m_shared = new ItemDrop.ItemData.SharedData
            {
                m_name = "regression-food", m_foodBurnTime = 100f,
                m_food = 80f, m_foodStamina = 60f, m_foodEitr = 40f,
            };
            player.GetFoods().Add(food);
            float baseHealth = (float)Get(player, "m_baseHP")!;
            float baseStamina = (float)Get(player, "m_baseStamina")!;
            Check(settings.ApplyOverlay("[Food] / Enabled=true\n[Food] / NoDegradation=true\n") == 2,
                "food no-degradation arrives through the synced overlay");
            Call(player, "UpdateFood", 0f, true);
            Check(Math.Abs(player.GetMaxHealth() - (baseHealth + 80f)) < 0.01f,
                "no-degradation reaches the native maximum health, not just food records");
            Check(Math.Abs((float)Get(player, "m_maxStamina")! - (baseStamina + 60f)) < 0.01f,
                "no-degradation reaches the native maximum stamina");
            Check(Math.Abs((float)Get(player, "m_maxEitr")! - 40f) < 0.01f,
                "no-degradation reaches the native maximum eitr");
            Check(food.m_time == 49f, "no-degradation leaves the food expiry timer running");
            Check(food.m_health == 80f && food.m_stamina == 60f && food.m_eitr == 40f,
                "food display values agree with native maximum benefits");
            settings.ApplyOverlay("[Food] / Enabled=true\n[Food] / NoDegradation=false\n");
            Call(player, "UpdateFood", 0f, true);
            float decay = Mathf.Pow(48f / 100f, 0.3f);
            Check(Math.Abs(player.GetMaxHealth() - (baseHealth + 80f * decay)) < 0.01f &&
                Math.Abs((float)Get(player, "m_maxStamina")! - (baseStamina + 60f * decay)) < 0.01f &&
                Math.Abs((float)Get(player, "m_maxEitr")! - 40f * decay) < 0.01f,
                "switching no-degradation off restores native decay for all benefits");
            settings.ApplyOverlay("[Food] / Enabled=false\n[Food] / NoDegradation=true\n");
            Call(player, "UpdateFood", 0f, true);
            Check(food.m_health < 80f && player.GetMaxHealth() < baseHealth + 80f,
                "disabled Food module preserves native decay even with NoDegradation configured");
            settings.ApplyOverlay("[Food] / Enabled=true\n[Food] / NoDegradation=true\n");
            food.m_time = 2f;
            Call(player, "UpdateFood", 0f, true);
            Check(food.m_time == 1f && player.GetMaxHealth() == baseHealth + 80f,
                "full benefits remain until the last food second");
            Call(player, "UpdateFood", 0f, true);
            Check(player.GetFoods().Count == 0 && player.GetMaxHealth() == baseHealth &&
                (float)Get(player, "m_maxStamina")! == baseStamina && (float)Get(player, "m_maxEitr")! == 0f,
                "expired food is removed and its benefits end normally");
        }
        finally { Set(typeof(FoodDurationModule), "_active", previous); }
    }

    private static void CopyItems(ZDO source, ZDO destination)
    {
        // Container storage also changed in 1.0. Exercise the installed game's exact format.
        byte[]? bytes = source.GetByteArray(ZDOVars.s_items);
        if (bytes != null) destination.Set(ZDOVars.s_items, (byte[])bytes.Clone());
        else destination.Set(ZDOVars.s_items, source.GetString(ZDOVars.s_items));
    }

    private static bool Contains(IReadOnlyList<Inventory> list, Inventory inventory)
    {
        foreach (Inventory candidate in list) if (ReferenceEquals(candidate, inventory)) return true;
        return false;
    }

    private static object? Get(object target, string name) =>
        AccessTools.Field(target as Type ?? target.GetType(), name).GetValue(target is Type ? null : target);
    private static void Set(object target, string name, object? value) =>
        AccessTools.Field(target as Type ?? target.GetType(), name).SetValue(target is Type ? null : target, value);
    private static void SetProperty(object target, string name, object value) =>
        AccessTools.Property(target.GetType(), name).SetValue(target, value, null);
    // The live map reads Port, BindIp and TextureSize only when it starts. Its Update must see a
    // change to any of them against the values of the last start so it can restart (0.13.22).
    private void TestMapStartSettings()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        Check(behaviour != null, "live map behaviour exists");
        object config = AccessTools.Field(behaviourType, "_config").GetValue(behaviour)!;
        MethodInfo changed = AccessTools.Method(behaviourType, "StartSettingsChanged");
        FieldInfo port = AccessTools.Field(behaviourType, "_attemptedPort");
        FieldInfo bindIp = AccessTools.Field(behaviourType, "_attemptedBindIp");
        FieldInfo textureSize = AccessTools.Field(behaviourType, "_attemptedTextureSize");
        object? oldPort = port.GetValue(behaviour), oldBindIp = bindIp.GetValue(behaviour), oldTexture = textureSize.GetValue(behaviour);
        int currentPort = (int)ReadMember(config, "Port")!;
        string currentBindIp = (string?)ReadMember(config, "BindIp") ?? "";
        int currentTexture = (int)ReadMember(config, "TextureSize")!;
        bool Changed() => (bool)changed.Invoke(behaviour, new[] { config })!;
        try
        {
            port.SetValue(behaviour, currentPort);
            bindIp.SetValue(behaviour, currentBindIp);
            textureSize.SetValue(behaviour, currentTexture);
            Check(!Changed(), "map start settings unchanged when they match the last start");
            port.SetValue(behaviour, currentPort + 1);
            Check(Changed(), "map sees a changed Port");
            port.SetValue(behaviour, currentPort);
            bindIp.SetValue(behaviour, currentBindIp + "x");
            Check(Changed(), "map sees a changed BindIp");
            bindIp.SetValue(behaviour, currentBindIp);
            textureSize.SetValue(behaviour, currentTexture * 2);
            Check(Changed(), "map sees a changed TextureSize");
        }
        finally
        {
            port.SetValue(behaviour, oldPort);
            bindIp.SetValue(behaviour, oldBindIp);
            textureSize.SetValue(behaviour, oldTexture);
        }
    }

    // A port that is busy when the map starts no longer leaves the map dead until the next server restart: the bind
    // is tried again every BindRetrySeconds. Uses a throwaway server object on its own port, so the fixture's map is
    // untouched; the real listener and the real bind path run.
    private void TestMapBindRetry()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        Check(behaviour != null, "live map behaviour exists for the bind retry check");
        var server = (LiveMapHttpServer)FormatterServices.GetUninitializedObject(typeof(LiveMapHttpServer));
        void SetField(string name, object? value) =>
            AccessTools.Field(typeof(LiveMapHttpServer), name).SetValue(server, value);
        var holder = new TcpListener(IPAddress.Any, 0);
        holder.Start();
        int busyPort = ((IPEndPoint)holder.LocalEndpoint).Port;
        SetField("_port", busyPort);
        SetField("_bindIp", string.Empty);
        SetField("_config", AccessTools.Field(behaviourType, "_config").GetValue(behaviour));
        SetField("_log", AccessTools.Field(behaviourType, "_log").GetValue(behaviour));
        try
        {
            server.Start();
            Check(!server.IsRunning, "a busy port leaves the map listener down at start");
            float retry = LiveMapHttpServer.BindRetrySeconds;
            Check(retry >= 5f && retry <= 120f, "the bind retry interval is sensible");
            server.RetryBindIfDue(100f);
            Check(!server.IsRunning, "the first frame after a failed bind only arms the retry");
            holder.Stop();
            server.RetryBindIfDue(100f + retry - 1f);
            Check(!server.IsRunning, "no bind is tried before the retry is due");
            server.RetryBindIfDue(100f + retry + 1f);
            Check(server.IsRunning, "the map listener binds once the port is free again");
            using (var client = new TcpClient())
            {
                client.Connect(IPAddress.Loopback, busyPort);
                Check(client.Connected, "the retried listener accepts connections on its port");
            }

            server.RetryBindIfDue(100f + (retry * 4f));
            Check(server.IsRunning, "a running listener is left alone by the retry");
        }
        finally
        {
            try
            {
                holder.Stop();
            }
            catch (SocketException)
            {
                // Already stopped above.
            }

            server.Stop();
        }
    }

    // The 127.0.0.1 fallback is not the end of the retry (0.13.31). Windows lets a program bind 127.0.0.1 while another
    // holds the same port on every address, so a busy port left the map answering this machine only, out of the
    // hosting relay's reach until a restart. Linux refuses that pair, so the holder here takes the port on one of this
    // machine's other addresses: the all-address bind fails and 127.0.0.1 binds, as on Windows. Real listener, real
    // sockets; a throwaway server object on its own port.
    private void TestMapLoopbackFallbackRetry()
    {
        IPAddress? outside = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        Check(outside != null, "fallback retry: this machine has an address besides loopback for the holder");
        if (outside == null)
        {
            return;
        }

        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        var server = (LiveMapHttpServer)FormatterServices.GetUninitializedObject(typeof(LiveMapHttpServer));
        void SetField(string name, object? value) =>
            AccessTools.Field(typeof(LiveMapHttpServer), name).SetValue(server, value);
        // The port must be free on every address and on 127.0.0.1 before the holder takes it on the outside address.
        // Picked only on the outside address, it could still be in use on 127.0.0.1 straight after another suite on
        // this machine (11/25, 11/30), and the map's fallback then had nowhere to bind: a red that was not the map's.
        TcpListener? holder = null;
        int port = 0;
        for (int attempt = 0; attempt < 10 && holder == null; attempt++)
        {
            TcpListener? candidate = null;
            try
            {
                var everyAddress = new TcpListener(IPAddress.Any, 0);
                everyAddress.Start();
                int candidatePort = ((IPEndPoint)everyAddress.LocalEndpoint).Port;
                everyAddress.Stop();
                candidate = new TcpListener(outside, candidatePort);
                candidate.Start();
                var loopbackProbe = new TcpListener(IPAddress.Loopback, candidatePort);
                loopbackProbe.Start();
                loopbackProbe.Stop();
                holder = candidate;
                port = candidatePort;
            }
            catch (SocketException)
            {
                candidate?.Stop();
            }
        }

        Check(holder != null, "fallback retry: a port free on every address and on 127.0.0.1 is held on " + outside + " only (10 tries)");
        if (holder == null)
        {
            return;
        }

        SetField("_port", port);
        SetField("_bindIp", string.Empty);
        SetField("_config", AccessTools.Field(behaviourType, "_config").GetValue(behaviour));
        SetField("_log", AccessTools.Field(behaviourType, "_log").GetValue(behaviour));
        bool Answers(IPAddress address)
        {
            try
            {
                using var client = new TcpClient();
                client.Connect(address, port);
                return client.Connected;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        try
        {
            server.Start();
            bool running = server.IsRunning, onFallback = server.OnLoopbackFallback, answers = Answers(IPAddress.Loopback);
            Check(running && onFallback && answers,
                "fallback retry: with the port taken on another address, the map listens on 127.0.0.1 only (the Windows case)" +
                (running && onFallback && answers ? string.Empty :
                    " [running=" + running + " on 127.0.0.1 fallback=" + onFallback + " answers on 127.0.0.1=" + answers + " port=" + port + "]"));
            float retry = LiveMapHttpServer.BindRetrySeconds;
            server.RetryBindIfDue(100f);
            server.RetryBindIfDue(100f + retry + 1f);
            Check(server.IsRunning && server.OnLoopbackFallback && Answers(IPAddress.Loopback),
                "fallback retry: while the port is still taken, the map stays on 127.0.0.1 and still answers there");
            AccessTools.Field(typeof(LiveMapHttpServer), "_activeRequests").SetValue(server, 1);
            holder.Stop();
            server.RetryBindIfDue(100f + (retry * 2f) + 2f);
            Check(server.OnLoopbackFallback && Answers(IPAddress.Loopback),
                "fallback retry: a request being answered (a host's save before a stop) holds the switch to the next try");
            AccessTools.Field(typeof(LiveMapHttpServer), "_activeRequests").SetValue(server, 0);
            server.RetryBindIfDue(100f + (retry * 3f) + 3f);
            Check(server.IsRunning && !server.OnLoopbackFallback && Answers(outside) && Answers(IPAddress.Loopback),
                "fallback retry: once the port is free on every address, the map switches over and answers on " + outside + " and 127.0.0.1");
            server.RetryBindIfDue(100f + (retry * 6f));
            Check(server.IsRunning && !server.OnLoopbackFallback, "fallback retry: a map on every address is left alone by the retry");
        }
        finally
        {
            try
            {
                holder.Stop();
            }
            catch (SocketException)
            {
                // Already stopped above.
            }

            server.Stop();
        }
    }

    // A listener that stops under the map (not our Stop, not a rebind) is bound again on the next frame (0.13.32).
    // Until then the listen loop ended (Mono throws HttpListenerException 500 at a waiting GetContext when its listener
    // is closed) while the map still held the dead listener, so the 30 s retry never ran and the map stayed down.
    // Real listener and sockets on a throwaway server object; the death is the listener closed under its own thread.
    private void TestMapListenerDeathRebinds()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        Check(behaviour != null, "listener death: live map behaviour exists");
        var server = (LiveMapHttpServer)FormatterServices.GetUninitializedObject(typeof(LiveMapHttpServer));
        void SetField(string name, object? value) =>
            AccessTools.Field(typeof(LiveMapHttpServer), name).SetValue(server, value);
        object? GetField(string name) => AccessTools.Field(typeof(LiveMapHttpServer), name)?.GetValue(server);
        // a port free on every address: a loopback-only probe once picked 10001 while something on this machine held it
        // on another address, so the map fell back to 127.0.0.1 and the "every address" check below failed (11/15)
        var probe = new TcpListener(IPAddress.Any, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        SetField("_port", port);
        SetField("_bindIp", string.Empty);
        SetField("_config", AccessTools.Field(behaviourType, "_config").GetValue(behaviour));
        SetField("_log", AccessTools.Field(behaviourType, "_log").GetValue(behaviour));
        bool Answers()
        {
            try
            {
                using var client = new TcpClient();
                client.Connect(IPAddress.Loopback, port);
                return client.Connected;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        bool WaitFor(Func<bool> condition)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.ElapsedMilliseconds > 3000)
                {
                    return false;
                }

                Thread.Sleep(25);
            }

            return true;
        }

        try
        {
            server.Start();
            Check(server.IsRunning && Answers(), "listener death: the map listens at start");
            float retry = LiveMapHttpServer.BindRetrySeconds;
            server.RetryBindIfDue(100f);
            Check(GetField("_deadListener") == null && server.IsRunning, "listener death: a healthy listener is never taken for dead");

            var first = (HttpListener)GetField("_listener")!;
            var firstThread = (Thread)GetField("_listenerThread")!;
            first.Close();
            Check(WaitFor(() => !firstThread.IsAlive), "listener death: the listen loop ends when its listener is closed under it");
            Check(ReferenceEquals(GetField("_deadListener"), first), "listener death: the loop marks the map's own listener as dead");
            Check(!Answers(), "listener death: the map port is down until the next frame");

            server.RetryBindIfDue(100f + 1f);
            Check(GetField("_deadListener") == null, "listener death: the next frame takes the mark");
            Check(server.IsRunning && !ReferenceEquals(GetField("_listener"), first) && Answers(),
                "listener death: the next frame binds a new listener and the map answers again");
            Check(!server.OnLoopbackFallback, "listener death: the new listener is on every address, not the 127.0.0.1 fallback");

            // a second death while the port is taken: the bind fails and the ordinary retry takes over
            var second = (HttpListener)GetField("_listener")!;
            var secondThread = (Thread)GetField("_listenerThread")!;
            var holder = new TcpListener(IPAddress.Loopback, port);
            holder.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            second.Close();
            Check(WaitFor(() => !secondThread.IsAlive) && ReferenceEquals(GetField("_deadListener"), second),
                "listener death: a second death is marked as well");
            holder.Start();
            try
            {
                server.RetryBindIfDue(200f);
                Check(GetField("_deadListener") == null, "listener death: the mark is taken even when the port is busy");
                Check(!ReferenceEquals(GetField("_listener"), second), "listener death: the dead listener is let go even when the port is busy");
            }
            finally
            {
                holder.Stop();
            }

            server.RetryBindIfDue(200f + retry + 1f);
            Check(server.IsRunning && Answers(), "listener death: with the port free again, the ordinary 30 s retry binds the map");

            // our own stop never counts as a death
            var last = (HttpListener)GetField("_listener")!;
            server.Stop();
            Check(GetField("_deadListener") == null, "listener death: our own Stop is not taken for a death");
            server.RetryBindIfDue(500f);
            Check(!server.IsRunning && !ReferenceEquals(GetField("_listener"), last), "listener death: nothing binds again after our own Stop");
        }
        finally
        {
            server.Stop();
        }
    }

    // The A2S responder gives up a socket that died under it instead of spinning on it (0.13.32). Until then a disposed
    // socket threw at once on every read and the loop went round again: one core busy until the server stopped, and the
    // responder never came back. Real UDP socket on its own port; the death is the socket closed under its thread.
    private void TestQueryResponderSocketDeath()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        var log = (ModLogger)AccessTools.Field(behaviourType, "_log").GetValue(behaviour)!;
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            port = ((IPEndPoint)probe.Client.LocalEndPoint).Port;
        }

        var responder = new ValheimOne.Query.QueryResponder(port, () => ValheimOne.Query.QuerySnapshot.Empty, log);
        bool Answers()
        {
            using var client = new UdpClient();
            client.Client.ReceiveTimeout = 1000;
            byte[] request = new byte[] { 0xff, 0xff, 0xff, 0xff, 0x54 }
                .Concat(System.Text.Encoding.ASCII.GetBytes("Source Engine Query\0")).ToArray();
            try
            {
                client.Send(request, request.Length, new IPEndPoint(IPAddress.Loopback, port));
                var from = new IPEndPoint(IPAddress.Any, 0);
                return client.Receive(ref from).Length > 4;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        bool WaitFor(Func<bool> condition)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.ElapsedMilliseconds > 3000)
                {
                    return false;
                }

                Thread.Sleep(25);
            }

            return true;
        }

        try
        {
            Check(responder.Start() && responder.IsRunning && Answers(), "query socket death: the responder answers an A2S info request");
            Check(ValheimOne.Query.QueryResponder.MaximumFailuresInARow >= 10, "query socket death: one stray failure never gives the socket up");
            var socket = (UdpClient)AccessTools.Field(typeof(ValheimOne.Query.QueryResponder), "_socket").GetValue(responder)!;
            socket.Close();
            Check(WaitFor(() => !responder.IsRunning), "query socket death: the worker ends instead of spinning on a closed socket");
            Check(responder.Start() && responder.IsRunning && Answers(), "query socket death: a new socket answers again");
        }
        finally
        {
            responder.Stop();
        }

        Check(!responder.IsRunning, "query socket death: our own Stop ends the worker");
    }

    // The map says once what it still waits for when the game has not let it start after WaitingLogSeconds (0.13.32;
    // ticket 769814: a server whose start another mod broke had the map on, its port never opened and nothing in the log).
    private void TestMapWaitingLine()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        string Waiting(params bool[] ready) =>
            (string)AccessTools.Method(behaviourType, "WaitingFor").Invoke(null, ready.Cast<object>().ToArray());
        bool ShouldLog(float since, float now, bool logged) =>
            (bool)AccessTools.Method(behaviourType, "ShouldLogWaiting").Invoke(null, new object[] { since, now, logged });
        float wait = (float)AccessTools.Field(behaviourType, "WaitingLogSeconds").GetRawConstantValue();
        Check(Waiting(true, true, true, true, true, true, true, true) == string.Empty, "map waiting: nothing missing names nothing");
        Check(Waiting(false, false, false, false, false, false, false, false) == "ZNet, WorldGenerator, ZoneSystem, ObjectDB items, ZNetScene prefabs, the world",
            "map waiting: before the game exists, the pieces are named in the game's own words");
        Check(Waiting(true, true, true, true, true, true, false, true) == "generated locations", "map waiting: a world still generating its locations says so");
        Check(Waiting(true, true, true, false, true, true, true, true) == "ObjectDB items", "map waiting: an empty item database says so");
        Check(wait >= 60f && wait <= 600f, "map waiting: the line waits a few minutes, not seconds");
        Check(!ShouldLog(-1f, 1000f, false), "map waiting: no line before the wait was first seen");
        Check(!ShouldLog(10f, 10f + wait - 1f, false), "map waiting: no line before the wait is long enough");
        Check(ShouldLog(10f, 10f + wait, false), "map waiting: one line once the wait is long enough");
        Check(!ShouldLog(10f, 10f + (wait * 5f), true), "map waiting: never a second line");
        Check(GameProcess.IsDedicatedServer, "map waiting: the harness is a dedicated server, so the line can show there and nowhere else");
    }

    private void TestRegionLabels()
    {
        Type catalog = AccessTools.TypeByName("ValheimOne.LiveMap.BiomeRegionCatalog");
        Type snapshot = AccessTools.TypeByName("ValheimOne.LiveMap.BiomeRegionSnapshot");
        int perBiome = (int)AccessTools.Field(catalog, "MaximumRegionsPerBiome").GetRawConstantValue();
        Check(perBiome == 6, "region labels keep six candidates per biome");
        IList NewCandidates() => (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(snapshot));
        object Region(string biome, long area) =>
            Activator.CreateInstance(snapshot, biome, biome, 0f, 0f, area);
        string Biome(object region) => (string)ReadMember(region, "Biome")!;
        long Area(object region) => (long)ReadMember(region, "Area")!;

        // Thirty large Mistlands patches used to take every slot ahead of a small swamp.
        IList crowded = NewCandidates();
        for (int i = 0; i < 30; i++) crowded.Add(Region("mistlands", 9_000_000 - i));
        for (int i = 0; i < 3; i++) crowded.Add(Region("swamp", 300_000 - i));
        object[] picked = ((Array)Call(catalog, "SelectRegions", crowded)!).Cast<object>().ToArray();
        Check(picked.Count(r => Biome(r) == "mistlands") == perBiome && picked.Count(r => Biome(r) == "swamp") == 3,
            "a crowded biome cannot push smaller swamps off the region list");
        Check(picked.Zip(picked.Skip(1), (a, b) => Area(a) >= Area(b)).All(x => x),
            "region candidates stay ordered largest first");

        IList many = NewCandidates();
        for (int biome = 0; biome < 12; biome++)
            for (int i = 0; i < 10; i++) many.Add(Region("b" + biome, 1_000_000 - (biome * 10) - i));
        Check(((Array)Call(catalog, "SelectRegions", many)!).Length == 60, "region list keeps its 60-name ceiling");

        // The real catalog on the fixture world, sampled from the live world generator.
        Func<bool> never = () => false;
        object[] world = ((Array)Call(catalog, "Build", WorldGenerator.instance, never)!).Cast<object>().ToArray();
        Dictionary<string, int> counts = world.GroupBy(Biome).ToDictionary(g => g.Key, g => g.Count());
        Logger.LogInfo("REGION LABELS " + string.Join(" ", counts.OrderBy(kv => kv.Key).Select(kv => kv.Key + "=" + kv.Value)));
        Check(world.Length > 0 && world.Length <= 60 && counts.Values.All(c => c <= perBiome),
            "fixture world region list respects the per-biome and total limits");
        Check(counts.ContainsKey("swamp") && counts.ContainsKey("mountain"),
            "fixture world names its swamps and mountains");
    }

    // Valheim 1.0 content the map and modules must know by name (checked on Valheim 1.0.20).
    private void TestValheimOneZeroData()
    {
        var known = new HashSet<string>(
            ZoneSystem.instance.m_locations.Where(l => l != null).Select(l => l.m_prefabName),
            StringComparer.Ordinal);
        (string Name, string Group)[] places =
        {
            ("MorkBorg", "dungeon_morkhalla"),
            ("TheHole01", "dungeon_windingtunnels"),
            ("BearCave", "dungeon_bearcave"),
            ("NorthVillage", "structure_deepnorth"),
            ("DN_hut01", "structure_deepnorth"),
            ("LumberCamp", "structure_deepnorth"),
            ("FrozenShip01_DN", "structure_shipwreck"),
            ("FrozenShip03_DN", "structure_shipwreck"),
            ("NorthMemorialPlace", "structure_runestone"),
            ("GoblinHut02", "structure_camp"),
            ("AncientUpgradeStation", "structure_forge"),
            ("DN_Bossroom", "boss"),
        };
        foreach (var (name, group) in places)
        {
            Check(known.Contains(name), "Valheim 1.0 location exists in this build: " + name);
            Check(PoiClassifier.Classify(name, false, false) == group, name + " is served on " + group);
            Check(PoiGroups.TryGet(group, out _), group + " is a defined map layer");
        }

        string[] dungeons = { "dungeon_bearcave", "dungeon_morkhalla", "dungeon_windingtunnels" };
        string[] labels = { "Bear Cave", "M\u00f6rkhalla", "Winding Tunnels" };
        for (int i = 0; i < dungeons.Length; i++)
            Check((string)Call(typeof(DungeonRegistry), "GetTypeLabel", dungeons[i], "")! == labels[i],
                "dungeon viewer names " + dungeons[i] + " " + labels[i]);

        // Each dungeon room's own name, read the way the dungeon viewer reads it. Valheim 1.0.30 renamed the room
        // reference's Name to name: a build bound to the old spelling threw MissingMethodException in
        // GetRoomDefinition, so every dungeon interior was drawn as an empty box (checked on Valheim 1.0.21 and 1.0.30).
        List<DungeonDB.RoomData> rooms = DungeonDB.GetRooms();
        Check(rooms != null && rooms.Count > 0, "the game's dungeon room list is loaded");
        var dungeonRegistry = new DungeonRegistry(ZoneSystem.instance, new ModLogger(Logger));
        int sampledRooms = Math.Min(25, rooms!.Count);
        int namedRooms = 0;
        foreach (DungeonDB.RoomData room in rooms.Take(sampledRooms))
        {
            object definition = Call(dungeonRegistry, "GetRoomDefinition", DungeonDB.instance, room.Hash)!;
            string roomName = (string)AccessTools.Property(definition.GetType(), "Name").GetValue(definition, null);
            if (!string.IsNullOrEmpty(roomName) && !roomName.StartsWith("room#", StringComparison.Ordinal)) namedRooms++;
        }
        Check(namedRooms == sampledRooms,
            "the dungeon viewer reads each sampled room's own name (" + namedRooms + " of " + sampledRooms + ")");

        // The game's own map colours: swamp is a warm brown, Mistlands a cool mauve.
        MapColor swamp = BiomePalette.Get(Heightmap.Biome.Swamp, 40f);
        MapColor mist = BiomePalette.Get(Heightmap.Biome.Mistlands, 40f);
        Check(swamp.Red > swamp.Green && swamp.Green > swamp.Blue, "swamp is drawn red-brown like the game's map");
        Check(mist.Blue > mist.Green && mist.Red > mist.Green, "Mistlands is drawn mauve like the game's map mist");

        // Gathering covers the Deep North wood, ice and ore.
        var gatherSettings = new ValheimOneConfig(Path.Combine(_root, "gathering-overlay.cfg"));
        var gathering = new GatheringModule(gatherSettings.Features);
        Check(gatherSettings.ApplyOverlay(
            "[Gathering] / Enabled=true\n[Gathering] / Timberwood=100\n" +
            "[Gathering] / Ice=100\n[Gathering] / PetrifiedTissue=100\n") == 4,
            "the Deep North gathering settings arrive through the synced overlay");
        var drops = new List<GameObject>();
        foreach (string item in new[] { "Frostwood", "Ice", "GoldOre", "Wood" })
        {
            GameObject prefab = ObjectDB.instance.GetItemPrefab(item);
            Check(prefab != null, "native material exists: " + item);
            drops.Add(prefab!);
        }
        AccessTools.Method(typeof(GatheringModule), "ScaleMaterialCounts", new[] { typeof(List<GameObject>) })
            .Invoke(gathering, new object[] { drops });
        Check(drops.Count(d => d.name == "Frostwood") == 2 && drops.Count(d => d.name == "Ice") == 2 &&
            drops.Count(d => d.name == "GoldOre") == 2 && drops.Count(d => d.name == "Wood") == 1,
            "Timberwood, Ice and Petrified Tissue drop counts follow their own settings");

        // The Frigid Kiln makes Liquid Frost from Ice and takes no ore.
        var productionSettings = new ValheimOneConfig(Path.Combine(_root, "frigid-overlay.cfg"));
        var production = new ProductionSpeedsModule(productionSettings.Features, new ModLogger(Logger));
        object? previousProduction = Get(typeof(ProductionSpeedsModule), "_active");
        try
        {
            Set(typeof(ProductionSpeedsModule), "_active", production);
            Smelter kiln = NewStation("piece_FrostKiln", new Vector3(820, 600, 700)).GetComponent<Smelter>();
            Check(kiln.m_conversion.Any(c => c.m_from == null && c.m_to != null && c.m_to.name == "FrozenFuel") &&
                kiln.m_fuelItem != null && kiln.m_fuelItem.name == "Ice" && kiln.m_maxOre == 0,
                "the frigid kiln burns ice into liquid frost without ore");
            float seconds = kiln.m_secPerProduct;
            int fuel = kiln.m_maxFuel;
            int perProduct = kiln.m_fuelPerProduct;
            Check(productionSettings.ApplyOverlay(
                "[ProductionSpeeds] / Enabled=true\n[ProductionSpeeds] / FrigidKilnProductionSeconds=7\n" +
                "[ProductionSpeeds] / FrigidKilnMaxFuel=9\n[ProductionSpeeds] / FrigidKilnFuelPerProduct=2\n") == 4,
                "the frigid kiln settings arrive through the synced overlay");
            Check(kiln.m_secPerProduct == 7 && kiln.m_maxFuel == 9 && kiln.m_fuelPerProduct == 2 && kiln.m_maxOre == 0,
                "live frigid kiln settings apply and leave it ore-free");
            productionSettings.ClearOverlay();
            Check(kiln.m_secPerProduct == seconds && kiln.m_maxFuel == fuel && kiln.m_fuelPerProduct == perProduct,
                "disabling production overrides restores the frigid kiln");
        }
        finally { Set(typeof(ProductionSpeedsModule), "_active", previousProduction); }

        // Deep North storage: Grausten chest and wardrobe.
        var containerSettings = new ValheimOneConfig(Path.Combine(_root, "containers-overlay.cfg"));
        var containers = new ContainerSizesModule(containerSettings.Features, new ModLogger(Logger));
        object? previousContainers = Get(typeof(ContainerSizesModule), "_active");
        try
        {
            Set(typeof(ContainerSizesModule), "_active", containers);
            Check(containerSettings.ApplyOverlay(
                "[ContainerSizes] / Enabled=true\n" +
                "[ContainerSizes] / GraustenChestColumns=6\n[ContainerSizes] / GraustenChestRows=7\n" +
                "[ContainerSizes] / WardrobeColumns=4\n[ContainerSizes] / WardrobeRows=12\n") == 5,
                "the Deep North storage settings arrive through the synced overlay");
            (string Prefab, int Columns, int Rows, int VanillaColumns, int VanillaRows)[] chests =
            {
                ("piece_chest_grausten", 6, 7, 8, 5),
                ("piece_chest_warderobe", 4, 12, 5, 10),
            };
            var built = new List<Container>();
            for (int i = 0; i < chests.Length; i++)
            {
                Container chest = NewStation(chests[i].Prefab, new Vector3(840 + i * 5, 600, 700)).GetComponent<Container>();
                built.Add(chest);
                Check(chest.m_width == chests[i].Columns && chest.m_height == chests[i].Rows &&
                    chest.GetInventory().GetWidth() == chests[i].Columns && chest.GetInventory().GetHeight() == chests[i].Rows,
                    chests[i].Prefab + " takes its own grid size");
            }
            containerSettings.ClearOverlay();
            for (int i = 0; i < chests.Length; i++)
                Check(built[i].m_width == chests[i].VanillaColumns && built[i].m_height == chests[i].VanillaRows,
                    "disabling container sizes restores " + chests[i].Prefab + " to its game grid");
        }
        finally { Set(typeof(ContainerSizesModule), "_active", previousContainers); }
    }

    // [Drops] DestructibleDrops shared one ItemData between its copies, so a chest filled from the
    // same DropTable seam stacked the object into itself up to the stack limit and listed it again:
    // minutes per chest with stack-size mods, and doubled slots in the save (0.13.24). Chest loot
    // now stays native, and the extras it still scales are separate items.
    private void TestDropsChestLoot()
    {
        var settings = new ValheimOneConfig(Path.Combine(_root, "drops-overlay.cfg"));
        var module = new ItemDropMultiplierModule(settings.Features);
        object? previous = Get(typeof(ItemDropMultiplierModule), "_active");
        try
        {
            Set(typeof(ItemDropMultiplierModule), "_active", module);
            Check(settings.ApplyOverlay("[Drops] / Enabled=true\n[Drops] / DestructibleDrops=400\n") == 2,
                "destructible drops at 400 percent arrives through the synced overlay");

            string[] prefabs = { "TreasureChest_forestcrypt", "TreasureChest_meadows", "TreasureChest_blackforest", "TreasureChest_mountaincave" };
            int chests = 0, items = 0;
            for (int i = 0; i < 24; i++)
            {
                string prefab = prefabs[i % prefabs.Length];
                Container chest = NewStation(prefab, new Vector3(900 + (i % 6) * 4, 600, 700 + (i / 6) * 4)).GetComponent<Container>();
                List<ItemDrop.ItemData> loot = chest.GetInventory().GetAllItems();
                var slots = new HashSet<Vector2i>();
                bool slotsUnique = loot.All(item => slots.Add(item.m_gridPos));
                Check(loot.Count > 0, prefab + " is filled with Drops on");
                Check(AllDistinct(loot), prefab + " holds no item object twice");
                Check(slotsUnique, prefab + " has one item per slot");
                Check(loot.Count <= chest.m_defaultItems.m_dropMax,
                    prefab + " keeps its native loot count (" + loot.Count + " of at most " + chest.m_defaultItems.m_dropMax + ")");
                Check(loot.All(item => item.m_stack >= 1 && item.m_stack <= item.m_shared.m_maxStackSize),
                    prefab + " stacks stay inside the item's stack limit");
                chests++;
                items += loot.Count;
            }
            Check(chests == 24 && items >= 24, "24 native loot chests filled with " + items + " items");
            CheckScaledExtras("after chests were filled");
            settings.ClearOverlay();
        }
        finally { Set(typeof(ItemDropMultiplierModule), "_active", previous); }
    }

    private void CheckScaledExtras(string when)
    {
        GameObject coins = ObjectDB.instance.GetItemPrefab("Coins");
        var table = new DropTable
        {
            m_drops = new List<DropTable.DropData>
            {
                new DropTable.DropData { m_item = coins, m_stackMin = 7, m_stackMax = 7, m_weight = 1f, m_dontScale = true },
            },
            m_dropMin = 2,
            m_dropMax = 2,
            m_dropChance = 1f,
        };
        var extras = new List<ItemDrop.ItemData>(table.GetDropListItems());
        Check(extras.Count == 10, "pickable and fishing extras still scale " + when + " (2 rolls x 5 = " + extras.Count + ")");
        Check(AllDistinct(extras), "every scaled extra is its own item " + when);
        Check(extras.All(item => item.m_stack == 7 && item.m_dropPrefab == coins), "scaled extras keep the rolled stack " + when);
    }

    private static bool AllDistinct(IList<ItemDrop.ItemData> items)
    {
        for (int i = 0; i < items.Count; i++)
            for (int j = i + 1; j < items.Count; j++)
                if (ReferenceEquals(items[i], items[j])) return false;
        return true;
    }

    // [Network] (0.13.25). The only send-queue read in the game, inside ZDOMan.SendZDOs, goes
    // through NetworkModule.QueueForSendGate. Run against the real method with a recording
    // socket: the stock rule stops a player's package at 10 KB, the lift lets up to 32 KB
    // through, the switch and the stand-down give back the game's own numbers, PlayFab counts
    // its real bytes in flight, and Steam's send-rate window follows the switch.
    private void TestNetworkSendLimit()
    {
        Check(new ItemDropMultiplierModule(new ValheimOneConfig(Path.Combine(_root, "class-drops.cfg")).Features).Classification == FeatureClassification.Synced,
            "Drops is labelled Synced (rolled in the nearby player's game)");
        Check(new GatheringModule(new ValheimOneConfig(Path.Combine(_root, "class-gathering.cfg")).Features).Classification == FeatureClassification.Synced,
            "Gathering is labelled Synced");
        Check(new WorldEventsModule(new ValheimOneConfig(Path.Combine(_root, "class-events.cfg")).Features).Classification == FeatureClassification.Synced,
            "Events is labelled Synced (guardian powers run in each player's game)");

        Patches? sendPatches = Harmony.GetPatchInfo(AccessTools.Method(typeof(ZDOMan), "SendZDOs"));
        Check(sendPatches != null && sendPatches.Transpilers.Any(p => p.owner == ValheimOnePlugin.PluginGuid),
            "the plugin rewrote the queue read in ZDOMan.SendZDOs");
        Patches? ratePatches = Harmony.GetPatchInfo(AccessTools.Method(typeof(ZSteamSocket), "RegisterGlobalCallbacks"));
        Check(ratePatches != null && ratePatches.Postfixes.Any(p => p.owner == ValheimOnePlugin.PluginGuid),
            "the plugin follows the game's Steam send-rate setup");
        Check(NetworkModule.IsLiftActive(), "the lift is on by default on a dedicated server with no other network mod");
        // The game's own Steam setup (150 KB/s fixed on its first socket), with the plugin's postfix after it.
        AccessTools.Method(typeof(ZSteamSocket), "RegisterGlobalCallbacks").Invoke(null, null);
        Check(SteamRate(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin) == NetworkModule.LiftedSendRateMin &&
              SteamRate(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax) == NetworkModule.LiftedSendRateMax,
            "after the game's Steam setup the send-rate window is 256 KB/s to 1 MB/s (game: 150 KB/s fixed)");

        var settings = new ValheimOneConfig(Path.Combine(_root, "network-overlay.cfg"));
        var module = new NetworkModule(settings.Features, new ModLogger(Logger));
        Check(module.Classification == FeatureClassification.ServerAuthoritative && module.Section == "Network",
            "[Network] is a server-side section that works for every player");
        object? previous = Get(typeof(NetworkModule), "_active");
        var zdos = new List<ZDO>();
        var foreign = new Harmony("test.foreign.sendqueue");
        var devcommands = new Harmony(NetworkModule.ServerDevcommandsGuid);
        try
        {
            Set(typeof(NetworkModule), "_active", module);
            Set(module, "_patched", true);
            Set(module, "_resolved", true);
            Set(module, "_standDownReason", null);

            Check(NetworkModule.QueueForSendGate(new RecordingSocket { Queue = 0 }) == -22528 &&
                  NetworkModule.QueueForSendGate(new RecordingSocket { Queue = 15000 }) == -7528 &&
                  NetworkModule.QueueForSendGate(new RecordingSocket { Queue = 40000 }) == 17472,
                "Steam queue is counted against a 32 KB window (22,528 bytes low)");

            Check(PlayFabGate(30000) == 7472 && PlayFabGate(50000) == 12500 && PlayFabGate(10000) == -12528,
                "PlayFab counts real bytes in flight against 32 KB, never above the game's own quarter-scaled figure");

            // A cluster of objects one player must receive: about 49 KB of world data.
            var center = new Vector3(5120f, 30f, 5120f);
            byte[] fill = new byte[100];
            for (int i = 0; i < 300; i++)
            {
                ZDO zdo = ZDOMan.instance.CreateNewZDO(center + new Vector3(i % 20, 0f, i / 20), "Wood".GetStableHashCode());
                zdo.Set("vo_network_fill", fill);
                zdos.Add(zdo);
            }

            int lifted = SendOnce(center, 0, out bool sentLifted);
            Check(sentLifted && lifted > 12000 && lifted < 33600,
                "with the lift one player's package reaches past 10 KB up to 32 KB (" + lifted + " bytes)");
            int liftedBusy = SendOnce(center, 11000, out bool sentBusy);
            Check(sentBusy && liftedBusy > 10240 && liftedBusy < 22500,
                "with 11 KB already on the way the lift still sends the rest of 32 KB (" + liftedBusy + " bytes)");
            SendOnce(center, 31000, out bool sentFull);
            Check(!sentFull, "with 31 KB on the way the lift sends nothing, like the game at 10 KB");

            Check(settings.ApplyOverlay("[Network] / Enabled=false\n") == 1 && !NetworkModule.IsLiftActive(),
                "the switch turns the lift off live");
            int stock = SendOnce(center, 0, out bool sentStock);
            Check(sentStock && stock > 8000 && stock < 10700, "switched off, the package stops at the game's 10 KB (" + stock + " bytes)");
            SendOnce(center, 11000, out bool sentStockBusy);
            Check(!sentStockBusy, "switched off, 11 KB on the way blocks the player as in the game");
            Check(NetworkModule.QueueForSendGate(new RecordingSocket { Queue = 4321 }) == 4321, "switched off, the game's queue figure passes through");
            Call(typeof(NetworkModule), "ApplySteamSendRates");
            Check(SteamRate(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin) == NetworkModule.VanillaSendRate &&
                  SteamRate(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax) == NetworkModule.VanillaSendRate,
                "switched off live, Steam's send rate goes back to the game's 150 KB/s");
            settings.ClearOverlay();
            Call(typeof(NetworkModule), "ApplySteamSendRates");
            Check(NetworkModule.IsLiftActive() &&
                  SteamRate(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax) == NetworkModule.LiftedSendRateMax,
                "switched back on live, the lift and the send-rate window return");

            // Stand-down: another mod that changes the queue, then Better Networking by its GUID.
            foreign.Patch(AccessTools.Method(typeof(ZSteamSocket), "GetSendQueueSize"),
                postfix: new HarmonyMethod(typeof(RuntimeRegression), nameof(ForeignQueuePostfix)));
            Set(module, "_resolved", false);
            Check(!NetworkModule.IsLiftActive() && (NetworkModule.StandDownReason ?? "").Contains("test.foreign.sendqueue"),
                "a mod that patches the queue makes the lift stand down and is named");
            Check(NetworkModule.QueueForSendGate(new RecordingSocket { Queue = 5000 }) == 5000, "standing down, the game's figure passes through");
            foreign.UnpatchSelf();
            Set(module, "_resolved", false);
            Set(module, "_standDownReason", null);
            Check(NetworkModule.IsLiftActive(), "the lift returns once no other mod changes the queue");
            foreign.Patch(AccessTools.Method(typeof(ZSteamSocket), "RegisterGlobalCallbacks"),
                postfix: new HarmonyMethod(typeof(RuntimeRegression), nameof(ForeignRatePostfix)));
            Set(module, "_resolved", false);
            Check(!NetworkModule.IsLiftActive() && (NetworkModule.StandDownReason ?? "").Contains("test.foreign.sendqueue"),
                "a mod that sets Steam's send rate makes the lift stand down too");
            foreign.UnpatchSelf();
            Set(module, "_resolved", false);
            Set(module, "_standDownReason", null);

            // Server Devcommands' ghost-mode patches on SendZDOs only look on (a void prefix and postfix).
            MethodInfo sendZdos = AccessTools.Method(typeof(ZDOMan), "SendZDOs");
            devcommands.Patch(sendZdos,
                prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(ObserverPrefix)),
                postfix: new HarmonyMethod(typeof(RuntimeRegression), nameof(ObserverPostfix)));
            Set(module, "_resolved", false);
            Check(NetworkModule.IsLiftActive() && NetworkModule.StandDownReason == null,
                "Server Devcommands' look-only prefix and postfix on SendZDOs leave the lift on");
            int beside = SendOnce(center, 0, out bool sentBeside);
            Check(sentBeside && beside > 12000, "beside Server Devcommands the package still reaches past 10 KB (" + beside + " bytes)");
            devcommands.Patch(sendZdos, prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(SkippingPrefix)));
            Set(module, "_resolved", false);
            Check(!NetworkModule.IsLiftActive() && (NetworkModule.StandDownReason ?? "").Contains(NetworkModule.ServerDevcommandsGuid),
                "a Server Devcommands prefix that could skip SendZDOs still makes the lift stand down");
            devcommands.UnpatchSelf();
            Set(module, "_resolved", false);
            Set(module, "_standDownReason", null);
            foreign.Patch(sendZdos, prefix: new HarmonyMethod(typeof(RuntimeRegression), nameof(ObserverPrefix)));
            Set(module, "_resolved", false);
            Check(!NetworkModule.IsLiftActive() && (NetworkModule.StandDownReason ?? "").Contains("test.foreign.sendqueue"),
                "the look-only exception is Server Devcommands' alone: any other mod on SendZDOs still counts");
            foreign.UnpatchSelf();
            Set(module, "_resolved", false);
            Set(module, "_standDownReason", null);
            Chainloader.PluginInfos["DIT.BetterNetworking10"] =
                (PluginInfo)FormatterServices.GetUninitializedObject(typeof(PluginInfo));
            Set(module, "_resolved", false);
            Check(!NetworkModule.IsLiftActive() && (NetworkModule.StandDownReason ?? "").Contains("Better Networking 1.0"),
                "the Better Networking 1.0 fork by its GUID makes the lift stand down");
            Chainloader.PluginInfos.Remove("DIT.BetterNetworking10");
            Set(module, "_resolved", false);
            Set(module, "_standDownReason", null);
            Chainloader.PluginInfos[NetworkModule.BetterNetworkingGuid] =
                (PluginInfo)FormatterServices.GetUninitializedObject(typeof(PluginInfo));
            Set(module, "_resolved", false);
            Check(!NetworkModule.IsLiftActive() && (NetworkModule.StandDownReason ?? "").Contains("Better Networking"),
                "Better Networking by its GUID makes the lift stand down");
            int bn = SendOnce(center, 0, out bool sentBn);
            Check(sentBn && bn < 10700, "standing down, the package stops at the game's 10 KB (" + bn + " bytes)");
        }
        finally
        {
            Chainloader.PluginInfos.Remove(NetworkModule.BetterNetworkingGuid);
            Chainloader.PluginInfos.Remove("DIT.BetterNetworking10");
            foreign.UnpatchSelf();
            devcommands.UnpatchSelf();
            settings.ClearOverlay();
            Set(typeof(NetworkModule), "_active", previous);
            Call(typeof(NetworkModule), "ApplySteamSendRates");
            foreach (ZDO zdo in zdos) ZDOMan.instance.DestroyZDO(zdo);
        }
    }

    // Pins, heatmap, timelapse and activity belong to one world (0.13.26). The first world on the new version gets a
    // copy of the old shared files, they stay where they were, and any later world starts empty.
    private void TestWorldData()
    {
        string root = Path.Combine(_root, "world-data");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(Path.Combine(root, "timelapse", "older"));
        var legacy = new Dictionary<string, string>
        {
            ["webpins.json"] = "{\"pins\":[{\"label\":\"old base\"}]}",
            ["heatmap.json"] = "{\"cells\":[1,2,3]}",
            ["ghosts.json"] = "[]",
            ["console-history.json"] = "[\"save\"]",
            ["activity-2026-10-20.jsonl"] = "{\"type\":\"join\"}\n",
            ["activity-2026-10-21.jsonl"] = "{\"type\":\"leave\"}\n",
            [Path.Combine("timelapse", "1760000000000.vof")] = "frame-a",
            [Path.Combine("timelapse", "older", "1750000000000.vof")] = "frame-b",
            ["leaderboards.json"] = "{\"seed\":1}",
        };
        foreach (KeyValuePair<string, string> file in legacy) File.WriteAllText(Path.Combine(root, file.Key), file.Value);
        Directory.CreateDirectory(Path.Combine(root, "worlds", "Saga_One.copying"));
        File.WriteAllText(Path.Combine(root, "worlds", "Saga_One.copying", "partial.json"), "half");

        string first = WorldDataDirectory.Resolve(root, "Saga One", new ModLogger(Logger));
        Check(first == Path.Combine(root, "worlds", "Saga_One"), "the first world gets its own folder named like its map cache");
        bool copiedAll = legacy.Where(f => f.Key != "leaderboards.json")
            .All(f => File.Exists(Path.Combine(first, f.Key)) && File.ReadAllText(Path.Combine(first, f.Key)) == f.Value);
        Check(copiedAll, "pins, heatmap, offline players, console history, activity and timelapse are copied into it");
        Check(legacy.All(f => File.Exists(Path.Combine(root, f.Key)) && File.ReadAllText(Path.Combine(root, f.Key)) == f.Value),
            "the old shared files stay where they were (copied, never moved)");
        Check(!File.Exists(Path.Combine(first, "leaderboards.json")), "the seed-checked leaderboard stays shared");
        Check(!Directory.Exists(Path.Combine(root, "worlds", "Saga_One.copying")) && !File.Exists(Path.Combine(first, "partial.json")),
            "a half-finished copy from an earlier crash is thrown away, never taken as done");
        string marker = File.ReadAllText(Path.Combine(root, "worlds", WorldDataDirectory.LegacyMarkerFile));
        Check(marker.Contains("world=Saga_One") && marker.Contains("copied_files=8"), "the marker names the world that got the copy");

        File.WriteAllText(Path.Combine(first, "webpins.json"), "{\"pins\":[]}");
        string second = WorldDataDirectory.Resolve(root, "Other World", null);
        Check(second == Path.Combine(root, "worlds", "Other_World") && Directory.GetFileSystemEntries(second).Length == 0,
            "a world switched to later starts empty instead of showing the old world's pins");
        string again = WorldDataDirectory.Resolve(root, "Saga One", null);
        Check(again == first && File.ReadAllText(Path.Combine(first, "webpins.json")) == "{\"pins\":[]}",
            "coming back to the first world keeps its own data and copies nothing again");

        Check(WorldDataDirectory.ReadWorldName(new[] { "valheim_server", "-name", "x", "-world", "Midgard" }) == "Midgard" &&
              WorldDataDirectory.ReadWorldName(new[] { "valheim_server", "-WORLD", "" }) == "Dedicated" &&
              WorldDataDirectory.ReadWorldName(new string[0]) == "Dedicated",
            "the world name comes from -world as the game reads it, else the game's own Dedicated");
        Check(WorldDataDirectory.SanitizeWorldName("../..") == "..___" && WorldDataDirectory.SanitizeWorldName("") == "world" &&
              WorldDataDirectory.SanitizeWorldName("a/b\\c:d") == "a_b_c_d" && WorldDataDirectory.SanitizeWorldName("..") == "world",
            "a world name cannot leave the worlds folder");

        // 0.13.33: a folder Windows' ordinary tools can open (a trailing dot is dropped by them, CON/NUL are devices).
        Check(WorldDataDirectory.SanitizeWorldName("Stone Keep.") == "Stone_Keep_" &&
              WorldDataDirectory.SanitizeWorldName("Saga...") == "Saga___" && WorldDataDirectory.SanitizeWorldName("...") == "___" &&
              WorldDataDirectory.SanitizeWorldName(new string('a', 79) + "..") == new string('a', 79) + "_",
            "a world name ending in a dot gets a folder that does not end in one");
        Check(WorldDataDirectory.SanitizeWorldName("CON") == "_CON" && WorldDataDirectory.SanitizeWorldName("nul") == "_nul" &&
              WorldDataDirectory.SanitizeWorldName("Com1.old") == "_Com1.old" && WorldDataDirectory.SanitizeWorldName("lpt9.") == "_lpt9_" &&
              WorldDataDirectory.SanitizeWorldName("CON." + new string('x', 90)) == "_CON." + new string('x', 75) &&
              WorldDataDirectory.SanitizeWorldName("aux" + new string('.', 80)).Length == 80,
            "a Windows device name (CON, NUL, COM1, LPT9, with or without an extension) gets a leading '_'");
        Check(WorldDataDirectory.SanitizeWorldName("Saga One") == "Saga_One" && WorldDataDirectory.SanitizeWorldName("Midgard.v2") == "Midgard.v2" &&
              WorldDataDirectory.SanitizeWorldName("Console") == "Console" && WorldDataDirectory.SanitizeWorldName("COM10") == "COM10" &&
              WorldDataDirectory.SanitizeWorldName(".hidden") == ".hidden",
            "every other world keeps the folder it had (no world's data moves)");
        string dotted = WorldDataDirectory.Resolve(root, "Stone Keep.", null);
        Check(dotted == Path.Combine(root, "worlds", "Stone_Keep_") && Directory.Exists(dotted),
            "a world named with a trailing dot keeps its pins and activity in worlds/Stone_Keep_");

        // The running plugin on the regression world.
        string world = WorldDataDirectory.SanitizeWorldName(WorldDataDirectory.ReadWorldName(Environment.GetCommandLineArgs()));
        string expected = Path.Combine(Paths.ConfigPath, "ValheimOne", "worlds", world);
        object plugin = Chainloader.PluginInfos[ValheimOnePlugin.PluginGuid].Instance;
        object liveMap = Get(plugin, "_liveMapModule")!;
        object activity = Get(plugin, "_activityLogModule")!;
        Check((string)Get(liveMap, "_worldDataDirectory")! == expected, "the live map keeps pins, heatmap and timelapse in " + world + "'s folder");
        Check((string)ReadMember(activity, "DataDirectory")! == expected, "the activity log writes into " + world + "'s folder");
        Check((string)Get(liveMap, "_dataDirectory")! == Path.Combine(Paths.ConfigPath, "ValheimOne"), "the item catalog cache stays shared");
    }

    // Live event streams are counted per view (0.13.26): public and shared viewers can no longer take the owner's slots.
    private void TestEventStreamSlots()
    {
        var slots = new EventStreamSlots();
        int Fill(EventStreamView view) { int n = 0; while (n < 50 && slots.TryAcquire(view)) n++; return n; }
        Check(Fill(EventStreamView.Public) == 2 && Fill(EventStreamView.Shared) == 3,
            "public streams stop at 2 and shared at 3");
        Check(Fill(EventStreamView.Admin) == 6, "the owner's admin view still gets all 6 of its own streams");
        slots.Release(EventStreamView.Public);
        Check(slots.TryAcquire(EventStreamView.Public) && !slots.TryAcquire(EventStreamView.Public),
            "a closed public stream frees exactly one public slot");
        for (int i = 0; i < 10; i++) slots.Release(EventStreamView.Shared);
        Check(slots.Count(EventStreamView.Shared) == 0 && Fill(EventStreamView.Shared) == 3,
            "extra releases never push a count below zero");
    }

    // 0.13.27: with [LiveMap] RelayKey set, only the hosting relay (the X-Relay-Key header) and the
    // machine itself (loopback, the host's stop script) are served.
    private void TestRelayKey()
    {
        const string key = "0123456789abcdef0123456789abcdef";
        IPAddress outside = IPAddress.Parse("203.0.113.7");
        Check(LiveMapHttpServer.RelayAllows("", outside, null), "an empty relay key serves every caller as before");
        Check(!LiveMapHttpServer.RelayAllows(key, outside, null), "with a relay key, an outside caller without it is refused");
        Check(!LiveMapHttpServer.RelayAllows(key, outside, ""), "an empty header is refused");
        Check(!LiveMapHttpServer.RelayAllows(key, outside, key.Substring(0, 31)), "a key one character short is refused");
        Check(!LiveMapHttpServer.RelayAllows(key, outside, key + "0"), "a key one character long is refused");
        Check(!LiveMapHttpServer.RelayAllows(key, outside, key.ToUpperInvariant()), "the key is case sensitive");
        Check(LiveMapHttpServer.RelayAllows(key, outside, key), "an outside caller with the key is served");
        Check(LiveMapHttpServer.RelayAllows(key, outside, " " + key + " "), "surrounding spaces in the header are ignored");
        Check(LiveMapHttpServer.RelayAllows(key, IPAddress.Loopback, null), "the machine itself (127.0.0.1) is served without the key");
        Check(LiveMapHttpServer.RelayAllows(key, IPAddress.IPv6Loopback, null), "the machine itself (::1) is served without the key");
        Check(LiveMapHttpServer.RelayAllows(key, IPAddress.Loopback.MapToIPv6(), null), "an IPv4-mapped loopback is served without the key");
        Check(!LiveMapHttpServer.RelayAllows(key, outside.MapToIPv6(), null), "an IPv4-mapped outside caller is still refused");
        Check(!LiveMapHttpServer.RelayAllows(key, null, null), "a caller with no known address must carry the key");
        Check(LiveMapHttpServer.RelayKeyHeader == "X-Relay-Key", "the relay header name matches the panel's");
    }

    // The map's AccessToken, ShareToken and RelayKey stay on the server: the settings a server pushes to its
    // players' ValheimOne at join, and the config reload log, never carry them. Uses the running plugin's own
    // settings, which this run fills with a real token and relay key.
    private void TestSyncedSecrets()
    {
        object plugin = Chainloader.PluginInfos[ValheimOnePlugin.PluginGuid].Instance;
        var settings = (ValheimOneConfig)AccessTools.Field(typeof(ValheimOnePlugin), "_settings").GetValue(plugin)!;
        string synced = ConfigSyncSerializer.Serialize(settings.Features);
        Check(synced.Contains("[LiveMap] / PublicView="), "the settings sent to players still carry the map's other settings");
        Check(settings.Features.TryGetFeature("LiveMap", out FeatureDefinition? map) && map != null, "the live map settings are registered");
        foreach (string key in new[] { "AccessToken", "ShareToken", "RelayKey" })
        {
            Check(map != null && map.TryGetKey(key, out IConfigEntry? entry) && entry != null && entry.Definition.IsSensitive,
                "[LiveMap] " + key + " is marked secret");
            Check(synced.IndexOf("[LiveMap] / " + key + "=", StringComparison.Ordinal) < 0,
                "[LiveMap] " + key + " is not in the settings sent to players");
        }

        string token = Environment.GetEnvironmentVariable("CONSOLE_PROBE_TOKEN") ?? "";
        string relay = Environment.GetEnvironmentVariable("VALHEIMONE_RELAY_KEY") ?? "";
        Check(token.Length > 0 && synced.IndexOf(token, StringComparison.Ordinal) < 0,
            "this run's admin token value is not in the settings sent to players");
        if (relay.Length > 0)
        {
            Check(synced.IndexOf(relay, StringComparison.Ordinal) < 0,
                "this run's relay key value is not in the settings sent to players");
        }

        // A live change of a map key goes through the hot reload, whose log line must not carry the value:
        // the runner checks afterwards that this value is in no log and that the reload line was written.
        string reloadShareToken = Environment.GetEnvironmentVariable("VALHEIMONE_RELOAD_SHARE_TOKEN") ?? "";
        if (reloadShareToken.Length > 0)
        {
            string configPath = Path.Combine(Paths.ConfigPath, "valheimone.cfg");
            string text = File.ReadAllText(configPath);
            var shareLine = new System.Text.RegularExpressions.Regex(@"^ShareToken *=.*$",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            Check(shareLine.Matches(text).Count == 1, "the config file has one ShareToken line to change live");
            File.WriteAllText(configPath, shareLine.Replace(text, "ShareToken = " + reloadShareToken));
        }
    }

    // [Server] player cap rewrites (issue #10, 2026-11-02). On the game build under test each rewrite must find its one
    // vanilla constant. When another plugin has already changed the same check (a self-hoster's log: "[Server] cap
    // transpiler expected exactly one 10 in ZNet.RPC_PeerInfo; found 0", three times), ValheimOne must stand aside for that
    // check only: no exception, the other plugin's patch and every later patch of the method keep working, and the rest of
    // [Server] and the handshake stay installed. VALHEIMONE_CAP_CONFLICT=1 adds a stand-in plugin that patches before
    // ValheimOne loads; without it the later-conflict case runs in this process.
    private void TestServerCapRewrite()
    {
        MethodInfo peerInfo = AccessTools.Method(typeof(ZNet), "RPC_PeerInfo");
        MethodInfo getNr = AccessTools.Method(typeof(ZNet), nameof(ZNet.GetNrOfPlayers));
        MethodInfo cap = AccessTools.Method(typeof(ServerHostModule), nameof(ServerHostModule.EffectiveMaxPlayers));
        MethodInfo capPlusOne = AccessTools.Method(typeof(ServerHostModule), nameof(ServerHostModule.EffectiveMaxPlayersPlusOne));
        string game = global::Version.GetVersionString();

        int anchored = CapConflictStandIn.CountAnchoredLimit(PatchProcessor.GetOriginalInstructions(peerInfo));
        List<CodeInstruction> joined = CapRewrite("JoinCapTranspiler", peerInfo);
        Check(anchored == 1 && joined.Count(c => c.Calls(cap)) == 1 && CapConflictStandIn.CountAnchoredLimit(joined) == 0,
            "server cap: game " + game + " has one player-limit 10 after GetNrOfPlayers in ZNet.RPC_PeerInfo (found " + anchored + ") and the join rewrite takes it");
        foreach (var (method, transpiler, replacement) in new[]
        {
            ("CreateLobby", "LobbyCapacityTranspiler", capPlusOne),
            ("CreateAndJoinNetwork", "NetworkCapacityTranspiler", capPlusOne),
            ("SetPlatformMatchmakingData", "PlatformCapacityTranspiler", cap),
        })
        {
            List<CodeInstruction> rewritten = CapRewrite(transpiler, AccessTools.Method(typeof(ZPlayFabMatchmaking), method));
            Check(rewritten.Count(c => c.Calls(replacement)) == 1, "server cap: game " + game + " ZPlayFabMatchmaking." + method + " capacity rewrite takes its one constant");
        }

        Patches peerPatches = Harmony.GetPatchInfo(peerInfo);
        Check(peerPatches != null && peerPatches.Postfixes.Any(p => p.owner == ValheimOnePlugin.PluginGuid && p.PatchMethod.Name == "PeerInfoPostfix"),
            "server cap: the handshake postfix on ZNet.RPC_PeerInfo is installed" + (CapConflictStandIn.Patched ? " with the other plugin present" : ""));
        foreach (string method in new[] { "CreateLobby", "CreateAndJoinNetwork", "SetPlatformMatchmakingData" })
        {
            Patches lobby = Harmony.GetPatchInfo(AccessTools.Method(typeof(ZPlayFabMatchmaking), method));
            Check(lobby != null && lobby.Transpilers.Any(p => p.owner == ValheimOnePlugin.PluginGuid),
                "server cap: the rest of [Server] is patched (ZPlayFabMatchmaking." + method + ")" + (CapConflictStandIn.Patched ? " with the other plugin present" : ""));
        }

        List<CodeInstruction> live = PatchProcessor.GetCurrentInstructions(peerInfo);
        if (CapConflictStandIn.Patched)
        {
            Check(live.Any(c => c.LoadsConstant(CapConflictStandIn.StandInLimit)) && !live.Any(c => c.Calls(cap)),
                "server cap: with another plugin owning the join check, its limit stands and ValheimOne's rewrite stands aside");
            return;
        }

        Check(live.Count(c => c.Calls(cap)) == 1, "server cap: the live join check calls ValheimOne's cap");
        var late = new Harmony("com.humangenome.valheimone.regression.latecap");
        Exception? thrown = null;
        try
        {
            late.Patch(peerInfo, transpiler: new HarmonyMethod(typeof(CapConflictStandIn), nameof(CapConflictStandIn.Transpiler)) { priority = Priority.First });
        }
        catch (Exception exception)
        {
            thrown = exception;
        }

        try
        {
            Check(thrown == null, "server cap: a plugin that changes the same check after ValheimOne loaded is not broken by it" +
                (thrown == null ? "" : " (" + (thrown.InnerException?.InnerException?.Message ?? thrown.InnerException?.Message ?? thrown.Message) + ")"));
            List<CodeInstruction> after = PatchProcessor.GetCurrentInstructions(peerInfo);
            Check(after.Any(c => c.LoadsConstant(CapConflictStandIn.StandInLimit)) && !after.Any(c => c.Calls(cap)),
                "server cap: that plugin's limit stands and ValheimOne's rewrite stands aside");
        }
        finally
        {
            late.UnpatchSelf();
        }

        Check(PatchProcessor.GetCurrentInstructions(peerInfo).Count(c => c.Calls(cap)) == 1,
            "server cap: once that plugin's patch is gone, ValheimOne's cap is back on the join check");
    }

    private static List<CodeInstruction> CapRewrite(string transpiler, MethodInfo original) =>
        ((IEnumerable<CodeInstruction>)Call(typeof(ServerHostModule), transpiler, PatchProcessor.GetOriginalInstructions(original))!).ToList();

    // One synced value a player's build cannot read skips only itself (after 0.13.29). Players on an older build than the
    // server are normal (471 of 533 handshakes read on 2026-10-28); one unreadable value used to reject the whole
    // server config on that player's PC ("Server config overlay rejected"), so every other synced setting fell back
    // to the player's own file. Server and player are two config files here, each with the keys its own build has.
    private void TestOverlaySkipsUnreadableValue()
    {
        string serverPath = Path.Combine(_root, "overlay-skip-server.cfg");
        File.WriteAllText(serverPath, "[OverlayProbe]\n\nEnabled = true\nRate = 12.5\nCount = 7\nLabel = north\nAddedLater = 3\n");
        var server = new ValheimOneConfig(serverPath);
        FeatureDefinition serverFeature = server.Features.Register("OverlayProbe", "OverlayProbe", FeatureClassification.Synced);
        serverFeature.Float("Rate", 1f, "a newer build widened this key from whole numbers to decimals");
        serverFeature.Int("Count", 1, "same kind on both builds");
        serverFeature.String("Label", "none", "same kind on both builds");
        serverFeature.Int("AddedLater", 0, "a key the older build does not have");
        string serialized = ConfigSyncSerializer.Serialize(server.Features);
        Check(serialized.Contains("[OverlayProbe] / Rate=12.5\n") && serialized.Contains("[OverlayProbe] / AddedLater=3\n"),
            "overlay skip: the newer server serializes a decimal Rate and a key the older build lacks");

        var player = new ValheimOneConfig(Path.Combine(_root, "overlay-skip-player.cfg"));
        FeatureDefinition playerFeature = player.Features.Register("OverlayProbe", "OverlayProbe", FeatureClassification.Synced);
        ConfigEntryInt rate = playerFeature.Int("Rate", 2, "the older build's whole-number Rate");
        ConfigEntryInt count = playerFeature.Int("Count", 1, "same kind on both builds");
        ConfigEntryString label = playerFeature.String("Label", "none", "same kind on both builds");
        playerFeature.TryGetKey("Enabled", out IConfigEntry? enabledEntry);
        var enabled = (ConfigEntryBool)enabledEntry!;

        var skipped = new List<string>();
        int applied = -1;
        Exception? thrown = null;
        try { applied = player.ApplyOverlay(serialized + "not a config line\n", skipped); }
        catch (Exception exception) { thrown = exception; }
        Check(thrown == null, "overlay skip: an unreadable value and a malformed line do not reject the server config" +
            (thrown == null ? "" : " (" + thrown.Message + ")"));
        Check(applied == 3 && enabled.Value && count.Value == 7 && label.Value == "north",
            "overlay skip: the readable values apply (Enabled, Count 7, Label north; applied " + applied + ")");
        Check(rate.Value == 2, "overlay skip: the unreadable Rate keeps the player's own value (" + rate.Value + ")");
        Check(skipped.Count == 2 &&
            skipped[0] == "[OverlayProbe] / Rate: '12.5' is not a valid Integer on this build" &&
            skipped[1].StartsWith("line " + (serialized.Count(c => c == '\n') + 1) + ": ", StringComparison.Ordinal) &&
            !skipped[1].Contains("not a config line"),
            "overlay skip: the skips name the key and value, and a malformed line only by its number: " + string.Join(" | ", skipped.ToArray()));
        Check(!skipped.Any(item => item.Contains("AddedLater")),
            "overlay skip: a key the older build does not have is still passed over without a word");
        Check(player.ApplyOverlay(serialized) == 3, "overlay skip: the one-argument ApplyOverlay skips the same way and does not throw");

        var log = new OverlaySkipLog();
        Check(log.TakeNew(skipped).Count == 2, "overlay skip log: first push logs both skips");
        Check(log.TakeNew(skipped).Count == 0, "overlay skip log: the same skips at the next push are not logged again");
        List<string> later = log.TakeNew(new[] { skipped[0], "[OverlayProbe] / Count: 'x' is not a valid Integer on this build" });
        Check(later.Count == 1 && later[0].Contains("Count"), "overlay skip log: a new skip is logged once");
        var flood = new OverlaySkipLog();
        Check(flood.TakeNew(Enumerable.Range(0, 300).Select(i => "skip " + i)).Count == OverlaySkipLog.MaxRemembered &&
            flood.TakeNew(new[] { "skip 299", "one more" }).Count == 0,
            "overlay skip log: bounded at " + OverlaySkipLog.MaxRemembered + " lines, nothing logged past it");

        string[] version = VersionInfo.PluginVersion.Split('.');
        string olderPatch = version[0] + "." + version[1] + ".0";
        string olderMinor = version[0] + "." + (int.Parse(version[1]) - 1) + ".99";
        Check(VersionInfo.IsCompatible(olderPatch, VersionInfo.NetworkConfigSchema) &&
            !VersionInfo.IsCompatible(olderMinor, VersionInfo.NetworkConfigSchema) &&
            !VersionInfo.IsCompatible(olderPatch, VersionInfo.NetworkConfigSchema + 1),
            "overlay skip: a player on an older patch (v" + olderPatch + ") still joins; another minor or schema does not");
    }

    // The world seed is on the admin status only: it shows where every boss altar, dungeon and ore field is. The live
    // checks below prove the running map's admin, shared and public answers; this pins the writer itself.
    private string _expectedSeedFragment = "";

    private void TestStatusSeed()
    {
        var admin = new System.Text.StringBuilder();
        LiveMapHttpServer.AppendSeedJson(admin, true, -123456789, "Ab\"c\\d");
        Check(admin.ToString() == ",\"seed\":-123456789,\"seedName\":\"Ab\\\"c\\\\d\"",
            "the admin status carries the numeric seed and the seed text, escaped (" + admin + ")");
        var other = new System.Text.StringBuilder();
        LiveMapHttpServer.AppendSeedJson(other, false, 42, "AnySeed");
        Check(other.Length == 0, "a shared or public status gets no seed at all");
        var empty = new System.Text.StringBuilder();
        LiveMapHttpServer.AppendSeedJson(empty, true, 7, null);
        Check(empty.ToString() == ",\"seed\":7,\"seedName\":\"\"", "a world without seed text still answers with an empty seedName");
        World? world = GameAccess.GetWorld();
        Check(world != null, "the running world is readable for the seed checks");
        var expected = new System.Text.StringBuilder();
        LiveMapHttpServer.AppendSeedJson(expected, true, world!.m_seed, world.m_seedName);
        _expectedSeedFragment = expected.ToString().Substring(1);
        Check(world.m_seedName == null || world.m_seed == world.m_seedName.GetStableHashCode(),
            "the numeric seed is the game's hash of the seed text (" + _expectedSeedFragment + ")");
    }

    // The entity layer and the object census read the world in one pass, a slice a frame, each slice
    // stopped by the clock (ZdoWorldWalker), instead of the game's search once per prefab.
    private void TestWorldWalk()
    {
        ZDOMan manager = ZDOMan.instance;
        long Walk(double budget, out ZdoWorldWalker walker)
        {
            long seen = 0;
            walker = new ZdoWorldWalker();
            walker.Begin();
            int guard = 0;
            while (!walker.Step(manager, _ => seen++, budget) && ++guard < 2000000) { }
            return seen;
        }

        Walk(50d, out _);
        long all = Walk(50d, out ZdoWorldWalker whole);
        int total = manager.NrOfObjects();
        Check(all == total, "one walk reads every object in the world (" + all + " of " + total + ")");
        Check(whole.SectorCount > 0 && whole.NonEmptySectors > 0 && whole.NonEmptySectors <= whole.SectorCount,
            "the walk counts the sectors in use (" + whole.NonEmptySectors + " of " + whole.SectorCount + ")");
        long sliced = Walk(0.05d, out ZdoWorldWalker small);
        Check(sliced == all, "a walk cut into 0.05 ms slices reads the same objects (" + sliced + ")");
        Check(small.Slices > 1, "a 0.05 ms budget spreads the walk over " + small.Slices + " slices");
        Check(small.WorstSliceMilliseconds < 5d,
            "no slice overruns a 0.05 ms budget by much (worst " + small.WorstSliceMilliseconds.ToString("0.000") + " ms)");

        // A portal built now is filed in its sector and in the game's portal lists: read once.
        ZDO portal = NewWorldObject(manager, "portal_wood", new Vector3(-2900f, 30f, 2700f));
        try
        {
            bool listed = false;
            foreach (object? list in GameAccess.GetPortalObjectLists(manager)?.Values ?? (IEnumerable)Array.Empty<object>())
                listed |= list is List<ZDO> zdos && zdos.Contains(portal);
            int visits = 0;
            var walker = new ZdoWorldWalker();
            walker.Begin();
            int guard = 0;
            while (!walker.Step(manager, z => { if (ReferenceEquals(z, portal)) visits++; }, 50d) && ++guard < 2000000) { }
            Check(visits == 1, "a new portal is read once (" + visits + " visits; in the portal lists too: " + listed + ")");
            Check(walker.ObjectsRead == manager.NrOfObjects(), "with a portal in both places the walk still reads every object once (" + walker.ObjectsRead + ")");
        }
        finally
        {
            manager.DestroyZDO(portal);
        }
    }

    // A bare world object of a prefab, as a ZNetView would file it (the game sets the prefab after creating it).
    private static ZDO NewWorldObject(ZDOMan manager, string prefab, Vector3 position)
    {
        int hash = prefab.GetStableHashCode();
        ZDO zdo = manager.CreateNewZDO(position, hash);
        zdo.SetPrefab(hash);
        return zdo;
    }

    private (LiveMapConfig Config, ModLogger Log) RunningMapParts()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null)!;
        return ((LiveMapConfig)AccessTools.Field(behaviourType, "_config").GetValue(behaviour)!,
                (ModLogger)AccessTools.Field(behaviourType, "_log").GetValue(behaviour)!);
    }

    private void TestEntityWalk()
    {
        (LiveMapConfig config, ModLogger log) = RunningMapParts();
        Check(config.EntityLayer, "the regression map runs with the entity layer on");
        ZDOMan manager = ZDOMan.instance;
        string[] names = { "Raft", "Karve", "VikingShip", "Cart", "portal_wood", "portal_stone", "Player_tombstone", "guard_stone", "bed", "piece_bed02" };
        var made = new List<ZDO>();
        try
        {
            for (int i = 0; i < names.Length; i++)
            {
                for (int copy = 0; copy < 2; copy++)
                {
                    made.Add(NewWorldObject(manager, names[i], new Vector3(-3000f + i * 70f, 30f, 2500f + copy * 900f)));
                }
            }

            made[16].Set(ZDOVars.s_ownerName, "Regression Sleeper");
            made[14].Set(ZDOVars.s_creatorName, "Regression Warden");

            EntityMapSnapshot RunScan(bool legacy, out EntityScanReport? report)
            {
                var tracker = new EntityTracker(config, new PositionHistory(), log) { LegacyScanOverride = legacy };
                tracker.NoteEntitiesRequested(true, true);
                float now = Time.realtimeSinceStartup;
                tracker.Tick(now);
                int guard = 0;
                while (tracker.IsScanning && ++guard < 2000000) tracker.Tick(now);
                report = tracker.LastScanReport;
                return tracker.Snapshot;
            }

            EntityMapSnapshot old = RunScan(true, out EntityScanReport? oldReport);
            EntityMapSnapshot walk = RunScan(false, out EntityScanReport? walkReport);
            static string Key(TrackedEntitySnapshot e) => e.Group + "/" + e.Prefab + "/" + e.Id;
            var oldKeys = new HashSet<string>(old.Entities.Select(Key));
            var walkKeys = new HashSet<string>(walk.Entities.Select(Key));
            Check(walkKeys.SetEquals(oldKeys) && walkKeys.Count >= made.Count,
                "the one-pass walk finds exactly what the per-prefab search finds (" + walkKeys.Count + " entities)");
            var walkIds = new HashSet<string>(walk.Entities.Select(e => e.Id));
            Check(made.All(z => walkIds.Contains(z.m_uid.UserID + ":" + z.m_uid.ID)),
                "every planted ship, cart, portal, tombstone, ward and bed is found");
            Check(walk.Groups.Select(g => g.Key + "=" + g.Count + (g.Truncated ? "+" : "")).SequenceEqual(
                      old.Groups.Select(g => g.Key + "=" + g.Count + (g.Truncated ? "+" : ""))),
                "the group counts match the old scan");
            Check(walk.Entities.Any(e => e.Group == "bed" && e.Owner == "Regression Sleeper") &&
                  walk.Entities.Any(e => e.Group == "ward" && e.Owner == "Regression Warden"),
                "bed and ward owners come through the walk");
            Check(oldReport != null && oldReport.Mode == "legacy" && oldReport.Passes == oldReport.Prefabs && oldReport.Prefabs >= 21,
                "the old scan reads the world once per prefab (" + oldReport?.Describe() + ")");
            Check(walkReport != null && walkReport.Mode == "walk" && walkReport.Passes == 1 &&
                  walkReport.Prefabs == oldReport!.Prefabs && walkReport.ObjectsRead >= manager.NrOfObjects() &&
                  walkReport.Entities == walk.Entities.Length,
                "the walk reads it once for all " + walkReport?.Prefabs + " prefabs (" + walkReport?.Describe() + ")");
            Check(walkReport!.WorstFrameMilliseconds < ZdoWorldWalker.DefaultBudgetMilliseconds + 3d,
                "a walk slice stays near its " + ZdoWorldWalker.DefaultBudgetMilliseconds + " ms budget");
        }
        finally
        {
            foreach (ZDO zdo in made) manager.DestroyZDO(zdo);
        }
    }

    private void TestObjectCensus()
    {
        (_, ModLogger log) = RunningMapParts();
        ZDOMan manager = ZDOMan.instance;
        const long builder = 424242424242L;
        var made = new List<ZDO>();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                ZDO piece = NewWorldObject(manager, "woodwall", new Vector3(-2800f + i * 3f, 30f, 2600f));
                piece.Set(ZDOVars.s_creator, builder);
                made.Add(piece);
            }

            ZDO bed = NewWorldObject(manager, "bed", new Vector3(-2790f, 30f, 2600f));
            bed.Set(ZDOVars.s_creator, builder);
            bed.Set(ZDOVars.s_owner, builder);
            bed.Set(ZDOVars.s_ownerName, "Regression Builder");
            made.Add(bed);

            var census = new ObjectCensus(log, () => false);
            Check(census.Snapshot.State == "idle" && census.Snapshot.ToJson(false).Contains("\"state\":\"idle\""), "a new census is idle");
            Check(census.Request() == ObjectCensusRequestResult.Started && census.Snapshot.Scanning, "a request starts a census");
            Check(census.Request() == ObjectCensusRequestResult.Running, "a second request while it runs joins it");
            int guard = 0;
            while (census.Snapshot.State != "ready" && census.Snapshot.State != "failed" && ++guard < 2000000) census.Tick();
            ObjectCensusSnapshot result = census.Snapshot;
            Check(result.State == "ready", "the census finishes (" + result.State + " " + result.Error + ")");
            Check(result.Objects == manager.NrOfObjects() && result.Objects == result.OwnedObjects + result.UnownedObjects &&
                  result.ZdoCount == manager.NrOfObjects(),
                "the census counts every object (" + result.Objects + ", " + result.OwnedObjects + " built by a player)");
            Check(census.CountOf("woodwall") >= 5 && census.CountOf("bed") >= 1, "planted pieces are counted by kind");
            bool sorted = true;
            for (int i = 1; i < result.Kinds.Length; i++) sorted &= result.Kinds[i - 1].Count >= result.Kinds[i].Count;
            Check(result.Kinds.Length == Math.Min(ObjectCensus.TopCount, result.KindsTotal) && sorted && result.Kinds[0].Prefab.Length > 0,
                "the 20 most common kinds, largest first (top: " + result.Kinds[0].Prefab + " " + result.Kinds[0].Count + ")");
            ObjectCensusOwner? top = result.Owners.FirstOrDefault(o => o.CreatorId == builder.ToString());
            Check(top != null && top.Name == "Regression Builder" && top.Objects >= 6,
                "the builder is named from the bed they own (" + top?.Name + ", " + top?.Objects + " objects)");
            Check(result.Frames >= 1 && result.WorstFrameMilliseconds < ObjectCensus.BudgetMilliseconds + 3d && result.FinishedUnixMs >= result.StartedUnixMs,
                "the census stays near its budget (" + result.Frames + " frames, worst " + result.WorstFrameMilliseconds.ToString("0.00") + " ms)");
            string json = result.ToJson(false);
            Check(json.Contains("\"state\":\"ready\"") && json.Contains("\"kinds\":[{\"prefab\":") &&
                  json.Contains("\"creatorId\":\"424242424242\",\"name\":\"Regression Builder\"") && !json.Contains("\"cached\""),
                "the census answer uses the agreed names");
            Check(census.Request() == ObjectCensusRequestResult.Cached && census.Snapshot.ToJson(true).Contains("\"cached\":true"),
                "a request within five minutes gets the last result back");
            var busy = new ObjectCensus(log, () => true);
            Check(busy.Request() == ObjectCensusRequestResult.Busy && busy.Snapshot.State == "idle",
                "while the bases survey walks the world, a census waits");
        }
        finally
        {
            foreach (ZDO zdo in made) manager.DestroyZDO(zdo);
        }
    }

    // The census on the running map, over HTTP: admin only, the console not needed.
    private void CheckLiveCensus(string root, string token)
    {
        // Right after a start the map's own bases survey (asked for by the timelapse) walks the world
        // too, and a census waits for it with 409 busy.
        string started = "";
        int startCode = 0;
        int busyAnswers = 0;
        DateTime startUntil = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < startUntil)
        {
            started = HttpCall(root, token, "POST", "/api/stats/objects", out startCode);
            if (startCode != 409) break;
            busyAnswers++;
            Thread.Sleep(1000);
        }

        LiveResult((startCode == 202 || startCode == 200) && started.Contains("\"budgetMs\":"),
            "the admin token starts an object census on the running map (HTTP " + startCode + ", " + busyAnswers +
            " busy answers while the bases survey ran)");
        string result = "";
        DateTime until = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < until)
        {
            result = HttpCall(root, token, "GET", "/api/stats/objects", out _);
            if (result.Contains("\"state\":\"ready\"") || result.Contains("\"state\":\"failed\"")) break;
            Thread.Sleep(500);
        }

        LiveResult(result.Contains("\"state\":\"ready\"") && !result.Contains("\"objects\":0,"),
            "the running map's census finishes and counts the world");
        string again = HttpCall(root, token, "POST", "/api/stats/objects", out int againCode);
        LiveResult(againCode == 200 && again.Contains("\"cached\":true"), "asking again at once returns the same census (HTTP " + againCode + ")");
        object? server = RunningMapServer();
        string shareToken = server == null ? "" : AccessTools.Property(server.GetType(), "ShareToken").GetValue(server, null) as string ?? "";
        HttpCall(root, shareToken, "GET", "/api/stats/objects", out int sharedCode);
        LiveResult(shareToken.Length > 0 && sharedCode == 404, "the shared link gets no census (HTTP " + sharedCode + ")");
        HttpCall(root, "", "POST", "/api/stats/objects", out int anonymousCode);
        // 401 while the map is token-locked; with the public map on, a token-free call is the public view: 404
        LiveResult(anonymousCode == 401 || anonymousCode == 404, "no token, no census (HTTP " + anonymousCode + ")");
    }

    private static object? RunningMapServer()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        return behaviour is null ? null : AccessTools.Field(behaviourType, "_httpServer").GetValue(behaviour);
    }

    private static string HttpCall(string root, string token, string method, string path, out int code)
    {
        var request = (HttpWebRequest)WebRequest.Create(root + path);
        request.Method = method;
        if (token.Length > 0) request.Headers["X-LiveMap-Token"] = token;
        request.Timeout = 5000;
        request.KeepAlive = false;
        if (method == "POST") request.ContentLength = 0;
        try
        {
            using var response = (HttpWebResponse)request.GetResponse();
            code = (int)response.StatusCode;
            using var reader = new StreamReader(response.GetResponseStream());
            return reader.ReadToEnd();
        }
        catch (WebException exception) when (exception.Response is HttpWebResponse refused)
        {
            code = (int)refused.StatusCode;
            refused.Close();
            return "";
        }
    }

    // /api/stats and its history need the access token but not the web console.
    private void TestConsoleGate()
    {
        Check(LiveMapHttpServer.ConsoleGateAllows("/api/stats", false, false) &&
              LiveMapHttpServer.ConsoleGateAllows("/api/stats/history", false, false),
            "the server numbers are served with the web console off");
        Check(!LiveMapHttpServer.ConsoleGateAllows("/api/console/exec", false, false) &&
              !LiveMapHttpServer.ConsoleGateAllows("/api/console/log", true, false) &&
              LiveMapHttpServer.ConsoleGateAllows("/api/console/log", true, true),
            "console commands and the console log still need the console on");
        Check(LiveMapHttpServer.ConsoleGateAllows("/api/admin/chat", false, false) &&
              LiveMapHttpServer.ConsoleGateAllows("/api/admin/tow", false, false) &&
              !LiveMapHttpServer.ConsoleGateAllows("/api/admin/kick", false, false),
            "chat and ship tow work without the console as before; kick does not");
    }

    private ModLogger RunningLog()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null)!;
        return (ModLogger)AccessTools.Field(behaviourType, "_log").GetValue(behaviour)!;
    }

    private static ActivityLogModule RunningActivityLog()
    {
        object plugin = Chainloader.PluginInfos[ValheimOnePlugin.PluginGuid].Instance;
        return (ActivityLogModule)AccessTools.Field(plugin.GetType(), "_activityLogModule").GetValue(plugin)!;
    }

    private static List<ActivityFeedEntry> FeedAfter(ActivityLogModule module, long cursor)
    {
        var entries = new List<ActivityFeedEntry>();
        module.CopyActivityAfter(cursor, 200, entries);
        return entries;
    }

    // The minute history keeps 24 hours across restarts and says how each run ended.
    private void TestStatsHistory()
    {
        ModLogger log = RunningLog();
        string dir = Path.Combine(_root, "stats-history-test");
        Directory.CreateDirectory(dir);
        long t0 = new DateTimeOffset(2026, 11, 4, 0, 10, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        string old = Path.Combine(dir, "stats-20000101.jsonl");
        File.WriteAllText(old, "{\"boot\":1}\n");
        static StatsSample Sample(long at, int players) => new StatsSample(at, 30f, 61.5f, 1700, 2, 4700000, 2400000000L, 3800000000L, players, players);

        var first = new StatsHistory(dir, log);
        first.Begin(t0, t0 + 1000);
        Check(!File.Exists(old), "history files older than two days are deleted at start");
        first.Add(Sample(t0 + 60000, 1), t0 + 60001);
        first.Add(Sample(t0 + 120000, 2), t0 + 120001);
        first.Flush();

        long t1 = t0 + 300000;
        var second = new StatsHistory(dir, log);
        second.Begin(t1, t1 + 1000);
        second.Add(Sample(t1 + 60000, 3), t1 + 60001);
        second.Flush();
        string json = second.BuildJson(0, t1 + 61000);
        Check(json.StartsWith("{\"intervalSeconds\":60,\"retentionMinutes\":1440,\"bootUnixMs\":" + t1, StringComparison.Ordinal),
            "the history answer starts with its interval, window and this run's start");
        Check(json.Contains("{\"bootUnixMs\":" + t0 + ",\"lastSampleUnixMs\":" + (t0 + 120000) + ",\"stop\":\"none\"}") &&
              json.Contains("{\"bootUnixMs\":" + t1 + ",\"lastSampleUnixMs\":" + (t1 + 60000) + ",\"stop\":\"running\"}"),
            "a run that ended without its clean line reads stop none; this one reads running");
        Check(json.Contains("\"samples\":[{\"unixMs\":" + (t0 + 60000) + ",\"frameAvgMs\":30,\"frameMaxMs\":61.5,\"frames\":1700,\"framesOver100Ms\":2,\"zdoCount\":4700000,\"monoHeapBytes\":2400000000,\"workingSetBytes\":3800000000,\"players\":1,\"peers\":1}"),
            "samples come back from disk with every field");
        string since = second.BuildJson(t0 + 60000, t1 + 61000);
        Check(!since.Contains("\"unixMs\":" + (t0 + 60000) + ",") && since.Contains("\"unixMs\":" + (t0 + 120000) + ","),
            "since returns only the newer minutes");

        second.WriteCleanStop(t1 + 90000);
        var third = new StatsHistory(dir, log);
        third.Begin(t1 + 200000, t1 + 201000);
        Check(third.BuildJson(0, t1 + 201000).Contains("{\"bootUnixMs\":" + t1 + ",\"lastSampleUnixMs\":" + (t1 + 60000) + ",\"stop\":\"clean\"}"),
            "a run that quit cleanly reads stop clean after the next start");
        third.Flush();

        var later = new StatsHistory(dir, log);
        later.Begin(t0 + 25L * 3600000L, t0 + 25L * 3600000L + 1000);
        string window = later.BuildJson(0, t0 + 25L * 3600000L + 1000);
        Check(!window.Contains("\"bootUnixMs\":" + t0 + ",") && !window.Contains("\"unixMs\":" + (t0 + 60000)),
            "minutes and runs older than 24 hours drop out");
        later.Flush();

        var ticking = new StatsHistory(Path.Combine(dir, "tick"), log);
        long m0 = t0 + 3600000;
        ticking.Begin(m0, m0);
        var gauges = new StatsGauges(123, 456, 789, 4, 5);
        ticking.Tick(0.02f, m0 + 500, () => gauges);
        for (int i = 0; i < 9; i++) ticking.Tick(0.02f, m0 + 1000 + i, () => gauges);
        ticking.Tick(0.25f, m0 + 30000, () => gauges);
        ticking.Tick(0.02f, m0 + 60000, () => gauges);
        string ticked = ticking.BuildJson(0, m0 + 60001);
        Check(ticked.Contains("{\"unixMs\":" + (m0 + 60000) + ",\"frameAvgMs\":39.17,\"frameMaxMs\":250,\"frames\":12,\"framesOver100Ms\":1,\"zdoCount\":123,\"monoHeapBytes\":456,\"workingSetBytes\":789,\"players\":4,\"peers\":5}"),
            "a minute's frames become one sample when the next minute starts (" + ticked.Substring(Math.Max(0, ticked.IndexOf("\"samples\""))) + ")");
        ticking.Flush();
    }

    // world.save at the save's real end with its duration; world.save_failed with the game's reason.
    private void TestWorldSaveEvents()
    {
        ActivityLogModule activity = RunningActivityLog();
        long cursor = activity.LatestActivityCursor;
        int saved = 0;
        var failures = new List<WorldSaveFailure>();
        Action onSaved = () => saved++;
        Action<WorldSaveFailure> onFailed = failure => failures.Add(failure);
        WorldSavePatch.WorldSaved += onSaved;
        WorldSavePatch.WorldSaveFailed += onFailed;
        try
        {
            Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(SaveSystem), "EndSave"))?.Postfixes.Count > 0 &&
                  Harmony.GetPatchInfo(AccessTools.Method(typeof(ZNet), "SaveWorld", new[] { typeof(bool) })) == null,
                "the save is followed at its end (SaveSystem.EndSave), no longer at its start (ZNet.SaveWorld)");
            const string marker = "ValheimOne runtime check: the game's own log line";
            string? stamped = null;
            Application.LogCallback probe = (condition, _, _) =>
            {
                if (condition != null && condition.IndexOf(marker, StringComparison.Ordinal) >= 0) stamped = condition;
            };
            Application.logMessageReceivedThreaded += probe;
            try
            {
                ZLog.Log(marker);
            }
            finally
            {
                Application.logMessageReceivedThreaded -= probe;
            }

            Check(stamped != null && WorldSavePatch.WithoutGameTimestamp(stamped).TrimEnd('\n') == marker,
                "a line the game logs through ZLog is read after its time stamp (" + stamped + ")");
            Check(WorldSavePatch.WithoutGameTimestamp("World save (5/5) FAILED. Total time [3ms]") == "World save (5/5) FAILED. Total time [3ms]" &&
                  WorldSavePatch.WithoutGameTimestamp("Cloud save to chunks failed!") == "Cloud save to chunks failed!",
                "a line with no time stamp is read as it is");
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            WorldSavePatch.OnWorldSaveStarted();
            Thread.Sleep(30);
            WorldSavePatch.EndSavePostfix(true);
            WorldSavePatch.Pump();
            Check(saved == 1 && WorldSavePatch.LastSavedUnixMs >= before && WorldSavePatch.LastSaveDurationMs >= 25,
                "a save that worked is reported at its end with its duration (" + WorldSavePatch.LastSaveDurationMs + " ms)");

            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.EndSavePostfix(false);
            WorldSavePatch.Pump();
            Check(failures.Count == 0, "a failed save waits for the game's reason before it is reported");
            WorldSavePatch.OnLogMessage(GameLogLine("World save (5/5) FAILED. Total time [3ms]"), "", LogType.Error);
            WorldSavePatch.Pump();
            Check(failures.Count == 1 && failures[0].Stage == "write" && failures[0].Message == "World save (5/5) FAILED. Total time [3ms]" &&
                  WorldSavePatch.LastSaveFailedUnixMs >= before,
                "a save the game could not write is reported as stage write with the game's line");

            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.OnLogMessage(GameLogLine("Error saving world! The disk is full  StackTrace: at ZNet.SaveWorldThread()"), "", LogType.Error);
            WorldSavePatch.EndSavePostfix(false);
            WorldSavePatch.Pump();
            Check(failures.Count == 2 && failures[1].Stage == "exception" && failures[1].Message == "Error saving world! The disk is full",
                "a save that threw is reported as stage exception, without the stack trace");

            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.EndSavePostfix(false);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            WorldSavePatch.Pump(now);
            WorldSavePatch.Pump(now + 3L * System.Diagnostics.Stopwatch.Frequency);
            Check(failures.Count == 3 && failures[2].Stage == "write" && failures[2].Message.Length == 0,
                "a failed save with no reason in the log is still reported after 2 s");

            List<ActivityFeedEntry> feed = FeedAfter(activity, cursor);
            Check(feed.Any(e => e.Type == "world.save" && e.DataJson.StartsWith("{\"durationMs\":", StringComparison.Ordinal)) &&
                  feed.Any(e => e.Type == "world.save_failed" && e.DataJson == "{\"stage\":\"exception\",\"message\":\"Error saving world! The disk is full\"}"),
                "the activity feed gets world.save with its duration and world.save_failed with stage and message");
        }
        finally
        {
            WorldSavePatch.WorldSaved -= onSaved;
            WorldSavePatch.WorldSaveFailed -= onFailed;
        }
    }

    // boss.defeated on every kill: the killing game sends the defeat key to the server each time.
    private void TestBossDefeated()
    {
        ActivityLogModule activity = RunningActivityLog();
        long cursor = activity.LatestActivityCursor;
        ZoneSystem zones = ZoneSystem.instance;
        MethodInfo rpc = AccessTools.Method(typeof(ZoneSystem), "RPC_SetGlobalKey", new[] { typeof(long), typeof(string) });
        MethodInfo remove = AccessTools.Method(typeof(ZoneSystem), "GlobalKeyRemove", new[] { typeof(string), typeof(bool) });
        Check(Harmony.GetPatchInfo(rpc)?.Prefixes.Count > 0, "the server's global key RPC is patched");
        bool had = zones.GetGlobalKeyExact("defeated_eikthyr");
        var seen = new List<ServerBossDefeatedEvent>();
        Action<ServerBossDefeatedEvent> onBoss = value => seen.Add(value);
        BossDefeatPatch.BossDefeated += onBoss;
        try
        {
            rpc.Invoke(zones, new object[] { 0L, "defeated_eikthyr" });
            rpc.Invoke(zones, new object[] { 0L, "defeated_eikthyr" });
            rpc.Invoke(zones, new object[] { 0L, "defeated_regression_wyrm" });
            rpc.Invoke(zones, new object[] { 0L, "regression_plainkey" });
            Check(seen.Count == 3, "three defeat keys, three boss events; a plain key, none (" + seen.Count + ")");
            Check(seen[0].Name == "Eikthyr" && seen[0].Key == "defeated_eikthyr" && seen[0].FirstTime == !had &&
                  !seen[1].FirstTime && zones.GetGlobalKeyExact("defeated_eikthyr"),
                "the first kill says firstTime, a repeat kill is still reported");
            Check(seen[2].Name == "Regression wyrm" && seen[2].FirstTime, "a boss the table does not know gets a readable name");
            List<ActivityFeedEntry> feed = FeedAfter(activity, cursor);
            Check(feed.Count(e => e.Type == "boss.defeated") == 3 &&
                  feed.Any(e => e.Type == "boss.defeated" && e.DataJson == "{\"name\":\"Eikthyr\",\"key\":\"defeated_eikthyr\",\"firstTime\":false}"),
                "the activity feed gets boss.defeated with name, key and firstTime");
        }
        finally
        {
            BossDefeatPatch.BossDefeated -= onBoss;
            if (!had) remove.Invoke(zones, new object[] { "defeated_eikthyr", true });
            remove.Invoke(zones, new object[] { "defeated_regression_wyrm", true });
            remove.Invoke(zones, new object[] { "regression_plainkey", true });
        }
    }

    private void TestRaidEventName()
    {
        ActivityLogModule activity = RunningActivityLog();
        long cursor = activity.LatestActivityCursor;
        activity.RecordRaidStarted("The ground is shaking", "army_eikthyr");
        activity.RecordRaidEnded("The ground is shaking", "army_eikthyr");
        List<ActivityFeedEntry> feed = FeedAfter(activity, cursor);
        Check(feed.Any(e => e.Type == "raid.start" && e.DataJson == "{\"name\":\"The ground is shaking\",\"event\":\"army_eikthyr\"}") &&
              feed.Any(e => e.Type == "raid.end" && e.DataJson.Contains("\"event\":\"army_eikthyr\"")),
            "raid start and end carry the game's event name next to its words");
        Check(activity.BootUnixMs == ProcessInfo.BootUnixMs && ProcessInfo.BootUnixMs > 0 &&
              ProcessInfo.BootUnixMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "the feed's boot time is the process start");
    }

    // The doctor's numbers on the running map, over HTTP with the access token.
    private void CheckLiveDoctor(string root, string token)
    {
        string stats = DoctorHttp(root, token, "/api/stats", false, out int statsCode, out _);
        LiveResult(statsCode == 200 && System.Text.RegularExpressions.Regex.IsMatch(stats, "\"workingSetBytes\":[1-9][0-9]{6,}"),
            "/api/stats reports the process working set (HTTP " + statsCode + ")");
        string status = DoctorHttp(root, token, "/api/status", false, out _, out _);
        LiveResult(status.Contains("\"lastSaveFailedUnixMs\":"), "the admin status carries the last failed save time");
        string activity = DoctorHttp(root, token, "/api/activity", false, out int activityCode, out _);
        LiveResult(activityCode == 200 && activity.Contains("\"bootUnixMs\":" + ProcessInfo.BootUnixMs + ","),
            "the activity feed names the boot its ids belong to");
        string history = "";
        int historyCode = 0;
        string encoding = "";
        DateTime until = DateTime.UtcNow.AddSeconds(75);
        while (DateTime.UtcNow < until)
        {
            history = DoctorHttp(root, token, "/api/stats/history", true, out historyCode, out encoding);
            if (history.Contains("\"samples\":[{")) break;
            Thread.Sleep(2000);
        }

        LiveResult(historyCode == 200 && encoding == "gzip", "the history answers gzipped when asked (HTTP " + historyCode + ", encoding '" + encoding + "')");
        LiveResult(history.Contains("{\"bootUnixMs\":" + ProcessInfo.BootUnixMs + ",") && history.Contains("\"stop\":\"running\"}"),
            "the history lists this run as running");
        LiveResult(history.Contains("\"samples\":[{\"unixMs\":"), "the history has the running server's first minute");
        DoctorHttp(root, "", "/api/stats/history", false, out int anonymous, out _);
        LiveResult(anonymous == 401, "no token, no history (HTTP " + anonymous + ")");
        string saves = "";
        DateTime saveUntil = DateTime.UtcNow.AddSeconds(150);
        while (DateTime.UtcNow < saveUntil)
        {
            saves = DoctorHttp(root, token, "/api/activity", false, out _, out _);
            if (System.Text.RegularExpressions.Regex.IsMatch(saves, "\"type\":\"world.save\",\"data\":\\{\"durationMs\":[1-9]")) break;
            Thread.Sleep(2000);
        }

        LiveResult(System.Text.RegularExpressions.Regex.IsMatch(saves, "\"type\":\"world.save\",\"data\":\\{\"durationMs\":[1-9]"),
            "a real save of the running world is reported at its end with its duration");
    }

    private static string DoctorHttp(string root, string token, string path, bool gzip, out int code, out string encoding)
    {
        encoding = "";
        var request = (HttpWebRequest)WebRequest.Create(root + path);
        if (token.Length > 0) request.Headers["X-LiveMap-Token"] = token;
        if (gzip) request.Headers["Accept-Encoding"] = "gzip";
        request.Timeout = 5000;
        request.KeepAlive = false;
        try
        {
            using var response = (HttpWebResponse)request.GetResponse();
            code = (int)response.StatusCode;
            encoding = response.Headers["Content-Encoding"] ?? "";
            Stream body = response.GetResponseStream();
            if (encoding == "gzip") body = new System.IO.Compression.GZipStream(body, System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(body);
            return reader.ReadToEnd();
        }
        catch (WebException exception) when (exception.Response is HttpWebResponse refused)
        {
            code = (int)refused.StatusCode;
            refused.Close();
            return "";
        }
    }

    // Which save answers a wait: only one that started after the request. A save already running
    // when the request came in ends first and does not count, even when the game raised the start
    // of the asked-for save before that running save ended.
    private void TestSaveWaitProof()
    {
        Func<bool> running = WorldSavePatch.SaveThreadRunning;
        try
        {
            Check(WorldSavePatch.CanSeeSaveThread, "the game's save thread can be seen");
            WorldSavePatch.SaveThreadRunning = () => false;
            WorldSavePatch.OnWorldSaveStarted();
            long requested = WorldSavePatch.StartSequence;
            Thread.Sleep(20);
            WorldSavePatch.EndSavePostfix(true);
            WorldSavePatch.Pump();
            string early = LiveMapHttpServer.WaitForSave(ConsoleSaveResult.Success(true), requested, 1, out string earlyOutcome);
            Check(earlyOutcome == "save not finished" && early.StartsWith("{\"ok\":false,\"saved\":false,\"error\":\"save not finished\"", StringComparison.Ordinal),
                "a save that started before the request does not answer it (" + early + ")");
            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.EndSavePostfix(true);
            WorldSavePatch.Pump();
            string ours = LiveMapHttpServer.WaitForSave(ConsoleSaveResult.Success(true), requested, 1, out string oursOutcome);
            Check(oursOutcome == "saved" && ours.StartsWith("{\"ok\":true,\"saved\":true,\"alreadySaving\":true,", StringComparison.Ordinal),
                "the save that started after it does (" + ours + ")");

            // The game raises the start of the asked-for save, then waits for the running save to end.
            WorldSavePatch.OnWorldSaveStarted();
            Thread.Sleep(30);
            long runningAtRequest = WorldSavePatch.StartSequence;
            WorldSavePatch.SaveThreadRunning = () => true;
            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.EndSavePostfix(true);
            WorldSavePatch.Pump();
            string queued = LiveMapHttpServer.WaitForSave(ConsoleSaveResult.Success(true), runningAtRequest, 0, out string queuedOutcome);
            Check(queuedOutcome == "save not finished",
                "the end of the save that was running does not answer for the save asked for during it (" + queued + ")");
            Check(WorldSavePatch.LastSavedStartSequence == runningAtRequest && WorldSavePatch.LastSaveDurationMs >= 25,
                "that end is paired with its own start (" + WorldSavePatch.LastSaveDurationMs + " ms)");
            WorldSavePatch.SaveThreadRunning = () => false;
            WorldSavePatch.EndSavePostfix(true);
            WorldSavePatch.Pump();
            string after = LiveMapHttpServer.WaitForSave(ConsoleSaveResult.Success(true), runningAtRequest, 1, out string afterOutcome);
            Check(afterOutcome == "saved" && WorldSavePatch.LastSavedStartSequence == runningAtRequest + 1 && WorldSavePatch.LastSaveDurationMs < 25,
                "the asked-for save answers when it ends, timed from its own start (" + after + ")");

            // A start that never got a save thread leaves no end; the next start replaces it.
            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.OnWorldSaveStarted();
            long replacing = WorldSavePatch.StartSequence;
            WorldSavePatch.EndSavePostfix(true);
            WorldSavePatch.Pump();
            Check(WorldSavePatch.LastSavedStartSequence == replacing, "a start whose save never began is replaced by the next one");

            WorldSavePatch.OnWorldSaveStarted();
            long again = WorldSavePatch.StartSequence - 1L;
            WorldSavePatch.OnLogMessage(GameLogLine("World save (5/5) FAILED. Total time [3ms]"), "", LogType.Error);
            WorldSavePatch.EndSavePostfix(false);
            WorldSavePatch.Pump();
            string failed = LiveMapHttpServer.WaitForSave(ConsoleSaveResult.Success(false), again, 1, out string failedOutcome);
            Check(failedOutcome == "save failed: write" && failed.Contains("\"error\":\"save failed\",\"stage\":\"write\",\"message\":\"World save (5/5) FAILED. Total time [3ms]\""),
                "a failed save answers with its stage and the game's line (" + failed + ")");
            string refused = LiveMapHttpServer.WaitForSave(ConsoleSaveResult.Failure("world not loaded"), again, 1, out _);
            Check(refused == "{\"ok\":false,\"saved\":false,\"error\":\"world not loaded\"}", "a save that could not start says why");
        }
        finally
        {
            WorldSavePatch.SaveThreadRunning = running;
        }
    }

    // The save a host makes before every stop goes to the game's world save directly. With the game's
    // Console gone (a mod built for an older game build can break Console.Awake), the console command
    // path fails and the direct save still writes the world.
    private void TestDirectSaveWithoutConsole()
    {
        Check(LiveMapHttpServer.ConsoleGateAllows("/api/admin/save", false, false), "the save is served with the web console off");
        FieldInfo consoleField = AccessTools.Field(typeof(global::Console), "m_instance");
        object? console = consoleField.GetValue(null);
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null)!;
        object bridge = AccessTools.Field(behaviourType, "_consoleBridge").GetValue(behaviour)!;
        World world = ZNet.World!;
        string folder = SaveSystem.GetWorldsSaveRootPath(world.m_fileSource) + "/" + world.m_worldName;
        consoleField.SetValue(null, null);
        try
        {
            object viaConsole = AccessTools.Method(bridge.GetType(), "ExecuteCommandOnMainThread").Invoke(bridge, new object[] { "save" })!;
            Check((string?)ReadMember(viaConsole, "Error") == "console unavailable", "with the Console gone, the console save fails (as on the broken server)");
            long requested = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long startsBefore = WorldSavePatch.StartSequence;
            DateTime newestBefore = NewestWrite(folder);
            ConsoleSaveResult result = ConsoleBridge.SaveOnMainThread(RunningLog());
            Check(result.Ok, "the direct save starts with the Console gone (" + result.Error + ")");
            WaitForSaveEnd(startsBefore + 1L);
            Check(WorldSavePatch.LastSavedStartSequence > startsBefore && WorldSavePatch.LastSavedUnixMs >= requested,
                "the direct save finished: lastSavedUnixMs moved on (" + (WorldSavePatch.LastSavedUnixMs - requested) + " ms after the request)");
            Check(NewestWrite(folder) > newestBefore, "the world folder was written (" + Path.GetFileName(folder) + ")");

            // Two saves asked for back to back: the game waits for the first before it starts the second.
            ZNet network = ZNet.instance!;
            network.Save(sync: false, saveOtherPlayerProfiles: false, waitForNextFrame: false);
            long betweenSaves = WorldSavePatch.StartSequence;
            ConsoleSaveResult second = ConsoleBridge.SaveOnMainThread(RunningLog());
            Check(second.Ok && WorldSavePatch.StartSequence == betweenSaves + 1L, "a save asked for while one runs is started after it");
            WaitForSaveEnd(betweenSaves + 1L);
            Check(WorldSavePatch.LastSavedStartSequence == betweenSaves + 1L, "and it is the asked-for save that answers, not the one before it");

            // The game declines a save it cannot make (here: a world that failed to load).
            ZNet.m_loadError = true;
            try
            {
                ConsoleSaveResult skipped = ConsoleBridge.SaveOnMainThread(RunningLog());
                Check(!skipped.Ok && skipped.Error == "the game skipped the save", "a save the game declines is reported at once (" + skipped.Error + ")");
            }
            finally
            {
                ZNet.m_loadError = false;
            }
        }
        finally
        {
            consoleField.SetValue(null, console);
        }
    }

    private static void WaitForSaveEnd(long sequence)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < until && WorldSavePatch.LastSavedStartSequence < sequence && WorldSavePatch.LastSaveFailedStartSequence < sequence)
        {
            Thread.Sleep(100);
            WorldSavePatch.Pump();
        }
    }

    private static DateTime NewestWrite(string folder)
    {
        DateTime newest = DateTime.MinValue;
        if (!Directory.Exists(folder)) return newest;
        foreach (string file in Directory.GetFiles(folder))
        {
            DateTime written = File.GetLastWriteTimeUtc(file);
            if (written > newest) newest = written;
        }

        return newest;
    }

    // The save over HTTP as the host calls it before a stop: ?wait answers when this save has ended.
    private void CheckLiveSave(string root, string token)
    {
        World? world = ZNet.World;
        string folder = world == null ? "" : SaveSystem.GetWorldsSaveRootPath(world.m_fileSource) + "/" + world.m_worldName;
        DateTime before = NewestWrite(folder);
        long requested = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string waited = PostAdmin(root, token, "/api/admin/save?wait=90", out int waitedCode);
        var saved = System.Text.RegularExpressions.Regex.Match(waited, "\"savedUnixMs\":([0-9]+)");
        LiveResult(waitedCode == 200 && waited.StartsWith("{\"ok\":true,\"saved\":true,", StringComparison.Ordinal) && saved.Success &&
                   long.Parse(saved.Groups[1].Value) >= requested && waited.Contains("\"durationMs\":"),
            "the save with wait answers when the save has ended (" + waited + ")");
        LiveResult(NewestWrite(folder) > before, "and the world folder was written by then");
        string quick = PostAdmin(root, token, "/api/admin/save", out int quickCode);
        LiveResult(quickCode == 200 && quick.StartsWith("{\"ok\":true,\"alreadySaving\":", StringComparison.Ordinal) && !quick.Contains("\"saved\""),
            "without wait the save answers at once in the old shape (" + quick + ")");
        PostAdmin(root, "", "/api/admin/save?wait=5", out int anonymous);
        LiveResult(anonymous == 401, "no token, no save (HTTP " + anonymous + ")");
    }

    private static string PostAdmin(string root, string token, string path, out int code)
    {
        var request = (HttpWebRequest)WebRequest.Create(root + path);
        request.Method = "POST";
        request.ContentLength = 0;
        if (token.Length > 0) request.Headers["X-LiveMap-Token"] = token;
        request.Timeout = 120000;
        request.ReadWriteTimeout = 120000;
        request.KeepAlive = false;
        try
        {
            using var response = (HttpWebResponse)request.GetResponse();
            code = (int)response.StatusCode;
            using var reader = new StreamReader(response.GetResponseStream());
            return reader.ReadToEnd();
        }
        catch (WebException exception) when (exception.Response is HttpWebResponse refused)
        {
            code = (int)refused.StatusCode;
            refused.Close();
            return "";
        }
    }

    // <world>.valheimone.json: valid JSON for any player name, written whole, never after a failed save.
    private void TestWorldSaveSummary()
    {
        string[] names = { "a\"b", "c\\d", "e\nf", "g\u0001h", "Ragnar \U0001FA93", "\uD800x", "p\u2028q", "</script>" };
        string json = WorldSaveSummary.BuildJson("World \"One\"", "AbCdEfGhIj", 42, new[] { "defeated_eikthyr" }, names, 1234567890123L, "0.13.29", "1.0.21");
        Check(json == "{\"worldName\":\"World \\\"One\\\"\",\"seedName\":\"AbCdEfGhIj\",\"day\":42,\"bossesDefeated\":[\"defeated_eikthyr\"]," +
                      "\"playersSinceLastSave\":[\"a\\\"b\",\"c\\\\d\",\"e\\nf\",\"g\\u0001h\",\"Ragnar \U0001FA93\",\"�x\",\"p\\u2028q\",\"</script>\"]," +
                      "\"savedUnixMs\":1234567890123,\"pluginVersion\":\"0.13.29\",\"gameVersion\":\"1.0.21\"}",
            "the summary escapes quotes, backslashes, control characters and U+2028, keeps real characters and replaces half pairs");
        string probe = Path.Combine(_root, "summary-names.json");
        File.WriteAllText(probe, json, new System.Text.UTF8Encoding(false));

        string dir = Path.Combine(_root, "summary-test");
        Directory.CreateDirectory(dir);
        string path = WorldSaveSummary.SummaryPath(dir, "Test World");
        Check(Path.GetFileName(path) == "Test World.valheimone.json", "the summary sits beside the world as <world>.valheimone.json");
        WorldSaveSummary.WriteAtomically(path, "{\"first\":1}");
        WorldSaveSummary.WriteAtomically(path, "{\"second\":2}");
        Check(File.ReadAllText(path) == "{\"second\":2}" && !File.Exists(path + ".tmp"),
            "a new summary replaces the old one whole and leaves no temporary file");

        World? world = ZNet.World;
        Check(world != null, "the running world is readable for the summary checks");
        string live = WorldSaveSummary.SummaryPath(SaveSystem.GetWorldsSaveRootPath(world!.m_fileSource), world.m_worldName);
        ZoneSystem zones = ZoneSystem.instance;
        MethodInfo rpc = AccessTools.Method(typeof(ZoneSystem), "RPC_SetGlobalKey", new[] { typeof(long), typeof(string) });
        MethodInfo remove = AccessTools.Method(typeof(ZoneSystem), "GlobalKeyRemove", new[] { typeof(string), typeof(bool) });
        bool had = zones.GetGlobalKeyExact("defeated_bonemass");
        try
        {
            rpc.Invoke(zones, new object[] { 0L, "defeated_bonemass" });
            DateTime before = File.Exists(live) ? File.GetLastWriteTimeUtc(live) : DateTime.MinValue;
            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.EndSavePostfix(true);
            WorldSavePatch.Pump();
            string written = WaitForFileChange(live, before, 5000);
            // An earlier test's save writes its summary on the thread pool and can land after `before`: wait for this save's own.
            string thisSave = "\"savedUnixMs\":" + WorldSavePatch.LastSavedUnixMs + ",";
            WaitUntil(5, () =>
            {
                try
                {
                    written = ReadShared(live);
                }
                catch (IOException)
                {
                    return false; // between the replace's two steps
                }

                return written.Contains(thisSave) && written.Contains("\"defeated_bonemass\"");
            });
            Check(written.Contains("\"worldName\":\"" + world.m_name + "\"") && written.Contains("\"seedName\":\"" + world.m_seedName + "\"") &&
                  written.Contains("\"bossesDefeated\":[") && written.Contains("\"defeated_bonemass\"") &&
                  written.Contains("\"playersSinceLastSave\":[]") && written.Contains("\"savedUnixMs\":" + WorldSavePatch.LastSavedUnixMs + ",") &&
                  written.Contains("\"pluginVersion\":\"" + ValheimOnePlugin.PluginVersion + "\"") && written.Contains("\"gameVersion\":\"1."),
                "a save that worked writes the summary beside the world (" + written + ")");
            DateTime afterGood = File.GetLastWriteTimeUtc(live);
            WorldSavePatch.OnWorldSaveStarted();
            WorldSavePatch.OnLogMessage(GameLogLine("Error saving world! regression check"), "", LogType.Error);
            WorldSavePatch.EndSavePostfix(false);
            WorldSavePatch.Pump();
            Thread.Sleep(1500);
            Check(File.GetLastWriteTimeUtc(live) == afterGood && File.ReadAllText(live) == written && !File.Exists(live + ".tmp"),
                "a failed save writes nothing new");
        }
        finally
        {
            if (!had) remove.Invoke(zones, new object[] { "defeated_bonemass", true });
        }
    }

    // A line as the game's ZLog.LogError hands it to Unity's log: its local time, ": ", the text and a new line.
    private static string GameLogLine(string text)
    {
        return DateTime.Now.ToString(CultureInfo.InvariantCulture) + ": " + text + "\n";
    }

    private static string WaitForFileChange(string path, DateTime before, int milliseconds)
    {
        DateTime until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > before) return File.ReadAllText(path);
            Thread.Sleep(50);
        }

        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    // [Server] NewWorldSeed: only a world that does not exist yet takes it, once; then it is cleared.
    private void TestNewWorldSeed()
    {
        Check(NewWorldSeed.IsValid("AbCdEfGh12") && NewWorldSeed.IsValid("x") && !NewWorldSeed.IsValid("") &&
              !NewWorldSeed.IsValid("ElevenChars") && !NewWorldSeed.IsValid("has space") && !NewWorldSeed.IsValid("emoji\U0001FA93"),
            "a seed is 1 to 10 letters or digits");
        object host = AccessTools.Field(typeof(ServerHostModule), "_active").GetValue(null)!;
        var server = (ServerConfig)AccessTools.Field(typeof(ServerHostModule), "_serverConfig").GetValue(host)!;
        ConfigEntryString setting = server.NewWorldSeed;
        ModLogger log = RunningLog();
        Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(World), nameof(World.GenerateSeed)))?.Prefixes.Count > 0,
            "the game's new-world seed is patched on the dedicated server");
        Func<string, bool> realExists = NewWorldSeed.WorldExists;
        try
        {
            setting.SetLocalValue("Seed42");
            NewWorldSeed.ResetForTest(setting, log, "NoSuchWorld");
            NewWorldSeed.WorldExists = _ => false;
            string first = World.GenerateSeed();
            string second = World.GenerateSeed();
            Check(first == "Seed42" && second != "Seed42" && second.Length == 10, "a new world takes the seed once; anything after gets a random one");

            NewWorldSeed.ResetForTest(setting, log, "SmokeWorld");
            NewWorldSeed.WorldExists = _ => true;
            Check(World.GenerateSeed() != "Seed42", "a world that exists (one being replaced after a load error) never takes the seed");

            setting.SetLocalValue("bad seed!");
            NewWorldSeed.ResetForTest(setting, log, "NoSuchWorld");
            NewWorldSeed.WorldExists = _ => false;
            Check(World.GenerateSeed() != "bad seed!", "a seed that is not letters and digits is not used");

            setting.SetLocalValue("Seed42");
            NewWorldSeed.ResetForTest(setting, log, ZNet.World!.m_name);
            NewWorldSeed.Settle();
            Check(setting.Value == "", "with the world already there the setting is ignored and cleared");

            string current = ZNet.World!.m_seedName;
            setting.SetLocalValue(current);
            NewWorldSeed.ResetForTest(setting, log, "NoSuchWorld");
            NewWorldSeed.WorldExists = _ => false;
            Check(World.GenerateSeed() == current, "the seed is handed over");
            NewWorldSeed.Settle();
            Check(setting.Value == "", "after the new world is made with it the setting is cleared");
        }
        finally
        {
            NewWorldSeed.WorldExists = realExists;
            setting.SetLocalValue(string.Empty);
        }
    }

    // The summary on the running map after a real save, read from disk off the main thread.
    // 0.13.32: a write that fails (a file held by a backup or a virus scan) no longer ends the activity writer for
    // the rest of the run. The events are kept, health says writes fail, and once the file can be written again
    // every kept event lands in order, then the console history too.
    private void TestActivityWriterRetries()
    {
        string dir = Path.Combine(_root, "activity-retry-" + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        string today = "activity-" + DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".jsonl";
        string blocker = Path.Combine(dir, today);
        Directory.CreateDirectory(blocker); // a folder where the day's file goes: opening it fails
        var worker = new ActivityLogWorker(dir, () => 7, new ModLogger(Logger));
        worker.Start();
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            worker.EnqueueActivity(new ActivityEventRecord(now, "regression.retry", "{\"n\":1}"));
            DateTime until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until && !worker.GetHealth(true).WriteFailingSinceUnixMs.HasValue) Thread.Sleep(50);
            ActivityLogHealthSnapshot failing = worker.GetHealth(true);
            Check(failing.WriteFailingSinceUnixMs.HasValue && !string.IsNullOrEmpty(failing.WriteError),
                "an activity write that fails shows in health as failing, with the error kind (" + failing.WriteError + ")");
            worker.EnqueueActivity(new ActivityEventRecord(now + 1, "regression.retry", "{\"n\":2}"));
            Thread.Sleep(1200);
            Check(worker.GetHealth(true).WriteFailingSinceUnixMs.HasValue, "the writer keeps failing while the file cannot be opened");
            Directory.Delete(blocker);
            string file = Path.Combine(dir, today);
            string text = "";
            until = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < until)
            {
                text = File.Exists(file) ? ReadShared(file) : "";
                if (!worker.GetHealth(true).WriteFailingSinceUnixMs.HasValue && text.Contains("\"n\":2")) break;
                Thread.Sleep(200);
            }

            int first = text.IndexOf("{\"n\":1}", StringComparison.Ordinal);
            int second = text.IndexOf("{\"n\":2}", StringComparison.Ordinal);
            Check(first >= 0 && second > first && text.IndexOf("{\"n\":1}", first + 1, StringComparison.Ordinal) < 0,
                "once the file can be written again both kept events land in order, once each");
            ActivityLogHealthSnapshot recovered = worker.GetHealth(true);
            Check(!recovered.WriteFailingSinceUnixMs.HasValue && recovered.WriteError == null && recovered.EventsWrittenToday == 2,
                "health reads writing again, with both events counted");

            // the console history's own file: its temporary file blocked, then freed
            string historyBlocker = Path.Combine(dir, "console-history.json.tmp");
            Directory.CreateDirectory(historyBlocker);
            worker.AppendConsoleHistory("regression", "vo retry", "ok", "ok");
            until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until && !worker.GetHealth(true).WriteFailingSinceUnixMs.HasValue) Thread.Sleep(50);
            Check(worker.GetHealth(true).WriteFailingSinceUnixMs.HasValue, "a console history write that fails also shows in health");
            Directory.Delete(historyBlocker);
            worker.EnqueueActivity(new ActivityEventRecord(now + 2, "regression.retry", "{\"n\":3}"));
            string history = Path.Combine(dir, "console-history.json");
            until = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < until && !(File.Exists(history) && ReadShared(history).Contains("vo retry") && ReadShared(file).Contains("\"n\":3"))) Thread.Sleep(200);
            Check(File.Exists(history) && ReadShared(history).Contains("vo retry") && ReadShared(file).Contains("{\"n\":3}"),
                "after the history file came free the writer saved the history and kept writing events");
        }
        finally
        {
            worker.StopAndFlush(2000);
        }
    }

    // 0.13.32: the write that fails on the file that is already open (a full disk), which the test above can't make.
    // A real ENOSPC: the writer's own descriptor is pointed at /dev/full, so write(2) itself fails.
    private void TestActivityOpenFileWriteFailure()
    {
        string dir = Path.Combine(_root, "activity-write-failure-" + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        DateTime day = DateTime.UtcNow.Date;
        string file = Path.Combine(dir, "activity-" + day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".jsonl");
        var worker = new ActivityLogWorker(dir, () => 7, new ModLogger(Logger));
        worker.Start();
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Action<int, long> put = (n, at) => worker.EnqueueActivity(new ActivityEventRecord(at, "regression.writefail", "{\"n\":" + n + "}"));
            Func<bool> failing = () => worker.GetHealth(true).WriteFailingSinceUnixMs.HasValue;
            put(1, now);
            WaitUntil(5, () => File.Exists(file) && ReadShared(file).Contains("{\"n\":1}"));
            int descriptor = FindDescriptor(file);
            Check(descriptor >= 0, "disk full: the activity writer holds its file open");
            if (descriptor < 0) return;

            int full = NativeOpen("/dev/full", OpenWriteOnly);
            Check(full >= 0 && NativeDup2(full, descriptor) == descriptor, "disk full: the open file's writes now fail with a real ENOSPC");
            NativeClose(full);
            int tail = NativeOpen(file, OpenWriteOnly | OpenAppend);
            byte[] torn = System.Text.Encoding.UTF8.GetBytes("{\"t\":1,\"type\":\"torn");
            NativeWrite(tail, torn, (IntPtr)torn.Length); // the part of a write that lands before the disk is full
            NativeClose(tail);

            put(2, now + 1);
            put(3, now + 2);
            put(4, now + 3);
            WaitUntil(5, failing);
            Check(failing(), "disk full: the failed write shows in health");
            Check(DescriptorTarget(descriptor) != "/dev/full", "disk full: the failed file handle is released at once, not left to the garbage collector");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            put(5, now + 4);
            WaitUntil(20, () => !failing() && ReadShared(file).Contains("{\"n\":5}"));
            string text = ReadShared(file);
            int previous = -1;
            bool complete = true;
            for (int n = 1; n <= 5; n++)
            {
                string data = "{\"n\":" + n + "}";
                int at = text.IndexOf(data, StringComparison.Ordinal);
                complete &= at > previous && text.IndexOf(data, at + 1, StringComparison.Ordinal) < 0;
                previous = at;
            }

            Check(complete, "disk full: every event of the failed write lands later, in order, once each");
            Check(!text.Contains("torn") && text.EndsWith("\n", StringComparison.Ordinal) && text.Split('\n').Count(line => line.Length > 0) == 5,
                "disk full: the part of the failed write that had landed is taken back, so every line is whole");
            ActivityLogHealthSnapshot after = worker.GetHealth(true);
            Check(!after.WriteFailingSinceUnixMs.HasValue && after.EventsWrittenToday == 5,
                "disk full: health reads writing again only with all five events on disk and counted once");

            // two days in one batch, the second day's file blocked: the first day's line is already written
            DateTime earlier = day.AddDays(-1);
            string earlierFile = Path.Combine(dir, "activity-" + earlier.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".jsonl");
            Directory.CreateDirectory(earlierFile);
            put(6, now + 5);
            put(7, new DateTimeOffset(earlier.AddHours(12), TimeSpan.Zero).ToUnixTimeMilliseconds());
            WaitUntil(5, failing);
            Directory.Delete(earlierFile);
            WaitUntil(20, () => !failing() && File.Exists(earlierFile) && ReadShared(earlierFile).Contains("{\"n\":7}"));
            string today = ReadShared(file);
            int six = today.IndexOf("{\"n\":6}", StringComparison.Ordinal);
            Check(six >= 0 && today.IndexOf("{\"n\":6}", six + 1, StringComparison.Ordinal) < 0 &&
                  File.Exists(earlierFile) && ReadShared(earlierFile).Contains("{\"n\":7}"),
                "disk full: a batch over two days never writes the finished day's events twice and never loses them");

            // the console history and last-seen spots, each with a real ENOSPC on its own write
            string history = Path.Combine(dir, "console-history.json");
            Check(NativeSymlink("/dev/full", history + ".tmp") == 0, "disk full: the console history's write now fails with a real ENOSPC");
            worker.AppendConsoleHistory("regression", "vo writefail", "ok", "ok");
            WaitUntil(5, failing);
            Check(failing(), "disk full: a failed console history write shows in health");
            File.Delete(history + ".tmp");
            WaitUntil(20, () => !failing() && File.Exists(history));
            Check(File.Exists(history) && ReadShared(history).Contains("vo writefail"), "disk full: the console history is written once the disk is free");

            string ghosts = Path.Combine(dir, "ghosts.json");
            Check(NativeSymlink("/dev/full", ghosts + ".tmp") == 0, "disk full: the last-seen spots' write now fails with a real ENOSPC");
            worker.UpsertGhost("Writefail", 10f, 20f, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 60L, true);
            put(8, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            WaitUntil(5, failing);
            Check(failing(), "disk full: a failed last-seen write shows in health");
            File.Delete(ghosts + ".tmp");
            WaitUntil(20, () => !failing() && File.Exists(ghosts));
            Check(File.Exists(ghosts) && ReadShared(ghosts).Contains("Writefail") && ReadShared(file).Contains("{\"n\":8}"),
                "disk full: the last-seen spots are written once the disk is free, and events keep landing");
        }
        finally
        {
            worker.StopAndFlush(2000);
        }
    }

    private const int OpenWriteOnly = 1;
    private const int OpenAppend = 1024;

    [DllImport("libc.so.6", EntryPoint = "open")]
    private static extern int NativeOpen(string path, int flags);

    [DllImport("libc.so.6", EntryPoint = "dup2")]
    private static extern int NativeDup2(int source, int target);

    [DllImport("libc.so.6", EntryPoint = "close")]
    private static extern int NativeClose(int descriptor);

    [DllImport("libc.so.6", EntryPoint = "write")]
    private static extern IntPtr NativeWrite(int descriptor, byte[] buffer, IntPtr count);

    [DllImport("libc.so.6", EntryPoint = "symlink")]
    private static extern int NativeSymlink(string target, string path);

    [DllImport("libc.so.6", EntryPoint = "readlink")]
    private static extern IntPtr NativeReadlink(string path, byte[] buffer, IntPtr size);

    private static string DescriptorTarget(int descriptor)
    {
        var buffer = new byte[4096];
        long length = NativeReadlink("/proc/self/fd/" + descriptor, buffer, (IntPtr)buffer.Length).ToInt64();
        return length > 0 ? System.Text.Encoding.UTF8.GetString(buffer, 0, (int)length) : string.Empty;
    }

    private static int FindDescriptor(string path)
    {
        string full = Path.GetFullPath(path);
        for (int descriptor = 3; descriptor < 4096; descriptor++)
        {
            if (DescriptorTarget(descriptor) == full) return descriptor;
        }

        return -1;
    }

    private static void WaitUntil(int seconds, Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until && !condition()) Thread.Sleep(20);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // 0.13.32: a shared-link editor changes only the pins made with its own browser key. The store keeps only the key's
    // SHA-256, in webpins-editors.json; webpins.json keeps its exact old format (0.13.31 reads it after a downgrade);
    // an admin pin and a pin from before 0.13.32 (no entry) change only from the admin view.
    private void TestWebPinEditorKeys()
    {
        var log = new ModLogger(new BepInEx.Logging.ManualLogSource("regression-webpin-editors"));
        string dir = Path.Combine(_root, "webpin-editors-test");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        string keyA = NewHex(16), keyB = NewHex(16);
        string hashA = WebPinStore.EditorKeyHash(keyA) ?? "", hashB = WebPinStore.EditorKeyHash(keyB) ?? "";
        Check(hashA.Length == 64 && hashA.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) && hashA != hashB,
            "web pin editor key: 32 lowercase hex characters give a 64-character SHA-256");
        Check(WebPinStore.EditorKeyHash(keyA.ToUpperInvariant()) == null && WebPinStore.EditorKeyHash(keyA.Substring(1)) == null &&
              WebPinStore.EditorKeyHash(keyA + "0") == null && WebPinStore.EditorKeyHash("g" + keyA.Substring(1)) == null &&
              WebPinStore.EditorKeyHash("") == null && WebPinStore.EditorKeyHash(null) == null,
            "web pin editor key: anything but exactly 32 lowercase hex characters is no key");

        string icon = WebPinStore.AllowedIcons[0];
        string sharedId, adminId, oldId;
        var store = new WebPinStore(dir, log);
        try
        {
            bool made = store.TryCreate(1f, 2f, icon, "shared", "Viking", hashA, out WebPinEntry? shared, out string e1);
            made &= store.TryCreate(3f, 4f, icon, "admin", "owner@example.com", null, out WebPinEntry? admin, out string e2);
            made &= store.TryCreate(5f, 6f, icon, "old", "Viking", out WebPinEntry? old, out string e3);
            Check(made && shared != null && admin != null && old != null,
                "web pin editor key: a shared pin with a key, an admin pin and a keyless pin are made (" + e1 + e2 + e3 + ")");
            sharedId = shared!.Id;
            adminId = admin!.Id;
            oldId = old!.Id;
            store.Snapshot(hashA, out HashSet<string> ownA);
            store.Snapshot(hashB, out HashSet<string> ownB);
            store.Snapshot(null, out HashSet<string> ownNone);
            Check(ownA.Count == 1 && ownA.Contains(sharedId) && ownB.Count == 0 && ownNone.Count == 0,
                "web pin editor key: only the key a pin was made with owns it; another key and no key own nothing");
            Check(!store.TryUpdate(sharedId, null, null, null, "b", null, hashB, false, out _, out string f1) && f1 == WebPinStore.ErrorForbidden &&
                  !store.TryUpdate(sharedId, null, null, null, "none", null, null, false, out _, out string f2) && f2 == WebPinStore.ErrorForbidden &&
                  !store.TryDelete(sharedId, hashB, false, out string f3) && f3 == WebPinStore.ErrorForbidden,
                "web pin editor key: another key or no key cannot change or delete a shared pin");
            Check(store.TryUpdate(sharedId, null, null, null, "mine", null, hashA, false, out WebPinEntry? changed, out _) && changed?.Label == "mine" &&
                  changed.Author == "Viking",
                "web pin editor key: the pin's own key changes it, and its author stays");
            Check(!store.TryUpdate(adminId, null, null, null, "x", null, hashA, false, out _, out _) && !store.TryDelete(adminId, hashA, false, out _) &&
                  !store.TryUpdate(oldId, null, null, null, "x", null, hashA, false, out _, out _) && !store.TryDelete(oldId, hashA, false, out _),
                "web pin editor key: no key changes an admin pin or a pin without a key");
            Check(store.TryUpdate(adminId, null, null, null, "admin2", null, null, true, out _, out _) &&
                  store.TryUpdate(oldId, null, null, null, "old2", null, null, true, out _, out _) &&
                  store.TryUpdate(sharedId, null, null, null, "mine2", null, null, true, out _, out _),
                "web pin editor key: the admin view changes every pin");
        }
        finally
        {
            store.Dispose();
        }

        string pinsText = File.ReadAllText(Path.Combine(dir, "webpins.json"));
        string editorsPath = Path.Combine(dir, WebPinStore.EditorsFileName);
        string editorsText = File.Exists(editorsPath) ? File.ReadAllText(editorsPath) : "";
        var oldShape = new System.Text.RegularExpressions.Regex(
            "^\\{\"revision\":[0-9]+,\"pins\":\\[(\\{\"id\":\"[0-9a-f]{12}\",\"x\":[-0-9.eE+]+,\"z\":[-0-9.eE+]+,\"icon\":\"[a-z_]+\",\"label\":\"[^\"]*\",\"author\":\"[^\"]*\"," +
            "\"checked\":(true|false),\"createdUnixMs\":[0-9]+,\"updatedUnixMs\":[0-9]+\\},?){3}\\]\\}$");
        Check(oldShape.IsMatch(pinsText) && pinsText.IndexOf("\"own\"", StringComparison.Ordinal) < 0 && pinsText.IndexOf(hashA, StringComparison.Ordinal) < 0,
            "web pin editor key: webpins.json keeps the 0.13.31 shape, field for field (" + pinsText.Length + " bytes)");
        Check(editorsText == "{\"version\":1,\"editors\":{\"" + sharedId + "\":\"" + hashA + "\"}}" && editorsText.IndexOf(keyA, StringComparison.Ordinal) < 0,
            "web pin editor key: the side file holds the shared pin's key hash only, never the key (" + editorsText + ")");

        // a new run reads the keys back; a removed pin takes its entry with it
        store = new WebPinStore(dir, log);
        try
        {
            Check(store.IsEditor(sharedId, hashA) && !store.IsEditor(adminId, hashA) && !store.IsEditor(oldId, hashA),
                "web pin editor key: after a restart the shared pin's key still owns it, and only it");
            Check(store.TryDelete(sharedId, hashA, false, out _) && !store.IsEditor(sharedId, hashA), "web pin editor key: its own key deletes the shared pin");
        }
        finally
        {
            store.Dispose();
        }

        Check(File.ReadAllText(editorsPath) == "{\"version\":1,\"editors\":{}}", "web pin editor key: a deleted pin's entry leaves the side file");

        // an entry for a pin that is gone is dropped; a side file that cannot be read costs no pin
        File.WriteAllText(editorsPath, "{\"version\":1,\"editors\":{\"" + adminId + "\":\"" + hashA + "\",\"0123456789ab\":\"" + hashB + "\"}}");
        store = new WebPinStore(dir, log);
        try
        {
            Check(store.Count == 2 && store.IsEditor(adminId, hashA) && !store.IsEditor("0123456789ab", hashB),
                "web pin editor key: an entry for a pin that is gone is dropped at load");
        }
        finally
        {
            store.Dispose();
        }

        File.WriteAllText(editorsPath, "{\"version\":1,\"editors\":{\"" + adminId + "\":\"" + hashA.ToUpperInvariant() + "\"}}");
        store = new WebPinStore(dir, log);
        try
        {
            Check(store.Count == 2 && !store.IsEditor(adminId, hashA) && !store.IsEditor(adminId, hashA.ToUpperInvariant()),
                "web pin editor key: a side file it cannot read keeps every pin and gives no shared key any pin");
        }
        finally
        {
            store.Dispose();
        }

        // a server from before 0.13.32: webpins.json alone; its pins change from the admin view only
        File.Delete(editorsPath);
        store = new WebPinStore(dir, log);
        try
        {
            store.Snapshot(hashA, out HashSet<string> none);
            Check(store.Count == 2 && none.Count == 0 && !store.TryUpdate(oldId, null, null, null, "x", null, hashA, false, out _, out _) &&
                  store.TryUpdate(oldId, null, null, null, "old3", null, null, true, out _, out _),
                "web pin editor key: pins from before 0.13.32 load, and only the admin view changes them");
        }
        finally
        {
            store.Dispose();
        }

        Check(!File.Exists(editorsPath), "web pin editor key: a server with no shared-link pin gets no side file");
        Directory.Delete(dir, true);
    }

    // 0.13.32: the shared link's activity feed leaves out admin entries (they name the operator) and the Steam ID of a join.
    private void TestSharedActivityFilter()
    {
        Check(LiveMapHttpServer.ActivityHiddenFromSharedView("admin.action") && LiveMapHttpServer.ActivityHiddenFromSharedView("admin.command") &&
              !LiveMapHttpServer.ActivityHiddenFromSharedView("player.join") && !LiveMapHttpServer.ActivityHiddenFromSharedView("world.save") &&
              !LiveMapHttpServer.ActivityHiddenFromSharedView("chat"),
            "shared activity: admin entries are left out, game events are kept");
        const string join = "{\"name\":\"Odd \\\",\\\"steamId\\\":\\\"1\\\" Viking\",\"steamId\":\"76561190000012345\"}";
        string shared = LiveMapHttpServer.ActivityDataForView("player.join", join, false);
        Check(shared == "{\"name\":\"Odd \\\",\\\"steamId\\\":\\\"1\\\" Viking\"}" &&
              LiveMapHttpServer.ActivityDataForView("player.join", join, true) == join,
            "shared activity: a join loses only its Steam ID field (a name holding that text keeps it), the admin view keeps it (" + shared + ")");
        Check(LiveMapHttpServer.ActivityDataForView("player.join", "{\"name\":\"Viking\"}", false) == "{\"name\":\"Viking\"}" &&
              LiveMapHttpServer.ActivityDataForView("player.leave", "{\"name\":\"Viking\",\"sessionSeconds\":5}", false) == "{\"name\":\"Viking\",\"sessionSeconds\":5}",
            "shared activity: a join without a Steam ID and other entries pass unchanged");
    }

    // 0.13.32, for a map that follows players over time: `platformId` (admin view only) names the player's account the way
    // the game's own ban list does, and stays when they rejoin or the server restarts, unlike `id` (their game session);
    // `facingDeg` is the way the body faces, from the rotation the player's game sends, so it turns with a player who
    // turns on the spot, unlike headingDeg (from movement). The checks reach PlayerIdentity and the new snapshot members
    // by name and record results instead of throwing, so this runner also builds and runs against a build without them
    // and shows which checks that build fails.
    private void TestPlayerIdentity()
    {
        Type? identity = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.PlayerIdentity");
        MethodInfo? platformIdOf = identity == null ? null : AccessTools.Method(identity, "PlatformId");
        MethodInfo? compassOf = identity == null ? null : AccessTools.Method(identity, "TryCompassDeg");
        MethodInfo? facingOf = identity == null ? null : AccessTools.Method(identity, "TryFacingDeg");
        IdentityResult(platformIdOf != null && compassOf != null && facingOf != null, "player identity: the build reads platform IDs and facing");
        if (platformIdOf == null || compassOf == null || facingOf == null) return;
        string Id(ISocket? socket) => (string)platformIdOf.Invoke(null, new object?[] { socket });

        // a real Steam connection gives the bare SteamID64; the game's own player list writes it "Steam_<id>"
        ZSteamSocket steam = SteamSocketFor(76561190000098765UL);
        IdentityResult(steam.GetHostName() == "76561190000098765" && Id(steam) == "Steam_76561190000098765",
            "player identity: a Steam connection is named Steam_<SteamID64> (" + steam.GetHostName() + " -> " + Id(steam) + ")");
        IdentityResult(Id(SteamSocketFor(0UL)) == "", "player identity: a Steam connection with no SteamID gets no key");
        // a real crossplay connection already gives "<Platform>_<id>"
        ZPlayFabSocket crossplay = PlayFabSocketFor("Xbox", "2535412345678901");
        IdentityResult(crossplay.GetHostName() == "Xbox_2535412345678901" && Id(crossplay) == "Xbox_2535412345678901" &&
                       Id(PlayFabSocketFor("Steam", "76561190000098765")) == "Steam_76561190000098765",
            "player identity: a crossplay connection keeps its platform form, and a Steam player gets the same key on both kinds of server");
        var odd = new[] { "recording", "", "Steam_", "Steam_0", "_123", "1Steam_5", "Steam_12 34", "Steam_12\"34", "10.0.0.5:2456",
            "Steam_" + new string('7', 65), new string('A', 33) + "_1" };
        string oddKeys = string.Join("|", odd.Select(host => Id(new StandInSocket(host))));
        IdentityResult(oddKeys == string.Join("|", odd.Select(_ => "")) && Id(null) == "" && Id(new StandInSocket(null)) == "",
            "player identity: an address, an empty or zero id, odd characters, a too-long value, no connection or a connection that throws give no key (" + oddKeys + ")");
        IdentityResult(Id(new StandInSocket("PlayStation_1234567890")) == "PlayStation_1234567890" &&
                       Id(new StandInSocket("Nintendo_ab12-cd.34")) == "Nintendo_ab12-cd.34",
            "player identity: other platforms' ids pass as the connection gives them");

        float? Compass(float x, float z)
        {
            object[] args = { x, z, 0f };
            return (bool)compassOf.Invoke(null, args) ? (float)args[2] : null;
        }

        IdentityResult(Compass(0f, 1f) == 0f && Compass(1f, 0f) == 90f && Compass(0f, -1f) == 180f && Compass(-1f, 0f) == 270f &&
                       Compass(-0.0001f, 1f) == 0f && Compass(0f, 0f) == null && Compass(float.NaN, 1f) == null,
            "player identity: compass degrees on the map's scale (0 = +z, 90 = +x), 359.99 is north, no ground direction gives none");

        float? Facing(ZDO? zdo)
        {
            object?[] args = { zdo, 0f };
            return (bool)facingOf.Invoke(null, args) ? (float)args[1]! : null;
        }

        ZDO body = ZDOMan.instance.CreateNewZDO(new Vector3(3100f, 30f, -2700f), 0);
        try
        {
            body.SetRotation(Quaternion.Euler(0f, 90f, 0f));
            float? east = Facing(body);
            // a body tilted on a ship or a slope still faces the way its yaw says
            body.SetRotation(Quaternion.Euler(12f, 225f, -7f));
            float? tilted = Facing(body);
            IdentityResult(east == 90f && tilted == 225f && Facing(null) == null,
                "player identity: facing comes from the player object's rotation (" + east + ", tilted " + tilted + "), none without one");
        }
        finally
        {
            ZDOMan.instance.DestroyZDO(body);
        }
    }

    private void IdentityResult(bool ok, string name)
    {
        LiveResult(ok, name);
        Logger.LogInfo((ok ? "IDENTITY PASS " : "IDENTITY FAIL ") + name);
    }

    private static ZSteamSocket SteamSocketFor(ulong steamId)
    {
        var socket = (ZSteamSocket)FormatterServices.GetUninitializedObject(typeof(ZSteamSocket));
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID64(steamId);
        AccessTools.Field(typeof(ZSteamSocket), "m_peerID").SetValue(socket, identity);
        return socket;
    }

    private static ZPlayFabSocket PlayFabSocketFor(string platform, string userId)
    {
        var socket = (ZPlayFabSocket)FormatterServices.GetUninitializedObject(typeof(ZPlayFabSocket));
        FieldInfo field = AccessTools.Field(typeof(ZPlayFabSocket), "m_platformPlayerId");
        field.SetValue(socket, Activator.CreateInstance(field.FieldType, platform, userId));
        return socket;
    }

    // The live map's own player loop, fed three made-up players for one snapshot: a Steam player, a crossplay player
    // and one whose connection gives nothing usable and whose player object is missing. The players are put into the
    // game's peer list and taken out again inside one main-thread step, so the game itself never sees them. Their
    // player objects sit 4 km from the world's centre, where nothing loads them, and are removed at the end.
    private void CheckLivePlayerIdentity(string root, string token)
    {
        object? server = RunningHttpServer();
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        string shareToken = server == null ? "" : AccessTools.Property(server.GetType(), "ShareToken").GetValue(server, null) as string ?? "";
        if (server == null || behaviour == null || shareToken.Length == 0 || token.Length == 0)
        {
            IdentityResult(false, "player identity live: the running map and its admin and share tokens are readable");
            return;
        }

        const string steamName = "Regression Steady";
        const string crossName = "Regression Cross";
        const string blankName = "Regression Blank";
        var bodies = new List<ZDO>();
        MethodInfo createZdo = AccessTools.Method(typeof(ZDOMan), "CreateNewZDO", new[] { typeof(ZDOID), typeof(Vector3), typeof(int) });
        ZDO Body(long session, Vector3 position, float yaw)
        {
            var zdo = (ZDO)createZdo.Invoke(ZDOMan.instance, new object[] { new ZDOID(session, 1u), position, 0 });
            zdo.SetRotation(Quaternion.Euler(0f, yaw, 0f));
            bodies.Add(zdo);
            return zdo;
        }

        ZNetPeer Peer(ISocket socket, long uid, ZDOID character, string name, Vector3 position) =>
            new(socket, server: false)
            {
                m_uid = uid,
                m_characterID = character,
                m_playerName = name,
                m_refPos = position,
                m_publicRefPos = true,
            };

        // one snapshot of the live map's own player loop with these players connected; held for two minutes so the
        // HTTP reads below see it, then let go
        void Snapshot(params ZNetPeer[] players)
        {
            var peers = (List<ZNetPeer>)AccessTools.Field(typeof(ZNet), "m_peers").GetValue(ZNet.instance);
            peers.AddRange(players);
            try
            {
                AccessTools.Method(behaviourType, "RefreshSnapshot").Invoke(behaviour, null);
            }
            finally
            {
                foreach (ZNetPeer player in players) peers.Remove(player);
            }

            AccessTools.Field(behaviourType, "_nextPlayerUpdate").SetValue(behaviour, Time.realtimeSinceStartup + 120f);
        }

        string PlayerIn(string json, string name)
        {
            var match = System.Text.RegularExpressions.Regex.Match(json, "\\{\"name\":\"" + name + "\"[^{}]*\\}");
            return match.Success ? match.Value : "";
        }

        bool Has(string player, string field) => System.Text.RegularExpressions.Regex.IsMatch(player, "\"" + field + "[,}]");
        var steamAt = new Vector3(4000f, 31f, 900f);
        var crossAt = new Vector3(-3900f, 44f, 1200f);
        var blankAt = new Vector3(3800f, 28f, -1800f);
        FieldInfo publicViewField = AccessTools.Field(server.GetType(), "_publicView");
        bool publicViewBefore = (bool)publicViewField.GetValue(server);
        try
        {
            // 1. three players connect: the Steam player faces east, the crossplay player south-west
            ZDO steamBody = null!;
            bool placed = OnMainThread(() =>
            {
                steamBody = Body(424201L, steamAt, 90f);
                ZDO crossBody = Body(424202L, crossAt, 225f);
                Snapshot(
                    Peer(SteamSocketFor(76561190000098765UL), 9001L, steamBody.m_uid, steamName, steamAt),
                    Peer(PlayFabSocketFor("Xbox", "2535412345678901"), 9002L, crossBody.m_uid, crossName, crossAt),
                    Peer(new StandInSocket("recording"), 9003L, new ZDOID(424203L, 1u), blankName, blankAt));
            }, 10000);
            string admin = HttpSend(root, token, "GET", "/api/players", null, null, 5000, out int adminCode);
            string steamPlayer = PlayerIn(admin, steamName), crossPlayer = PlayerIn(admin, crossName), blankPlayer = PlayerIn(admin, blankName);
            IdentityResult(placed && adminCode == 200 && steamPlayer.Length > 0 && crossPlayer.Length > 0 && blankPlayer.Length > 0,
                "player identity live: the admin view lists the three players (HTTP " + adminCode + ")");
            IdentityResult(steamPlayer.Contains("\"platformId\":\"Steam_76561190000098765\"") &&
                           crossPlayer.Contains("\"platformId\":\"Xbox_2535412345678901\"") && blankPlayer.Contains("\"platformId\":\"\""),
                "player identity live: the admin view names each player's account by platformId, empty when the connection gives none (" + steamPlayer + ")");
            IdentityResult(Has(steamPlayer, "facingDeg\":90") && Has(crossPlayer, "facingDeg\":225") && !blankPlayer.Contains("facingDeg") &&
                           Has(steamPlayer, "headingDeg\":0") && steamPlayer.Contains("\"id\":\"424201\""),
                "player identity live: facingDeg is the way each body faces (none without a player object) while headingDeg stays 0 for a player who has not moved");

            // 2. the Steam player turns on the spot to face west: facing follows, heading and speed do not move
            bool turned = OnMainThread(() =>
            {
                steamBody.SetRotation(Quaternion.Euler(0f, 270f, 0f));
                Snapshot(Peer(SteamSocketFor(76561190000098765UL), 9001L, steamBody.m_uid, steamName, steamAt));
            }, 10000);
            string afterTurn = PlayerIn(HttpSend(root, token, "GET", "/api/players", null, null, 5000, out _), steamName);
            IdentityResult(turned && Has(afterTurn, "facingDeg\":270") && Has(afterTurn, "headingDeg\":0") && Has(afterTurn, "speedMps\":0"),
                "player identity live: a player who turns on the spot is drawn facing the new way (" + afterTurn + ")");

            // 3. the shared link and the public map never get the account, in any form; the shared link gets the facing
            string shared = HttpSend(root, shareToken, "GET", "/api/players", null, null, 5000, out int sharedCode);
            publicViewField.SetValue(server, true);
            string open = HttpSend(root, "", "GET", "/api/players", null, null, 5000, out int publicCode);
            publicViewField.SetValue(server, publicViewBefore);
            bool Clean(string json) => json.IndexOf("platformId", StringComparison.Ordinal) < 0 &&
                                       json.IndexOf("76561190000098765", StringComparison.Ordinal) < 0 &&
                                       json.IndexOf("2535412345678901", StringComparison.Ordinal) < 0;
            IdentityResult(sharedCode == 200 && PlayerIn(shared, steamName).Length > 0 && Clean(shared) && Has(PlayerIn(shared, steamName), "facingDeg\":270"),
                "player identity live: the shared link lists the players with their facing and without any account id");
            IdentityResult(publicCode == 200 && open.Contains("\"players\":[{") && Clean(open) && open.IndexOf("facingDeg", StringComparison.Ordinal) < 0,
                "player identity live: the public map lists positions only, no account id and no facing (" + open.Length + " bytes)");

            // 4. the Steam player leaves and joins again: a new game session (a new `id`), the same platformId
            bool rejoined = OnMainThread(() =>
            {
                ZDO again = Body(424204L, steamAt, 180f);
                Snapshot(Peer(SteamSocketFor(76561190000098765UL), 9004L, again.m_uid, steamName, steamAt));
            }, 10000);
            string afterRejoin = PlayerIn(HttpSend(root, token, "GET", "/api/players", null, null, 5000, out _), steamName);
            IdentityResult(rejoined && afterRejoin.Contains("\"id\":\"424204\"") && afterRejoin.Contains("\"platformId\":\"Steam_76561190000098765\"") &&
                           Has(afterRejoin, "facingDeg\":180"),
                "player identity live: after a rejoin `id` is new (424201 -> 424204) and platformId is the same (" + afterRejoin + ")");
        }
        catch (Exception exception)
        {
            IdentityResult(false, "player identity live: " + exception.GetType().Name + ": " + exception.Message);
        }
        finally
        {
            publicViewField.SetValue(server, publicViewBefore);
            // let the map take its next snapshot from the real (empty) peer list, and take the player objects away
            OnMainThread(() =>
            {
                AccessTools.Field(behaviourType, "_nextPlayerUpdate").SetValue(behaviour, 0f);
                foreach (ZDO zdo in bodies) ZDOMan.instance.DestroyZDO(zdo);
            }, 10000);
            DateTime until = DateTime.UtcNow.AddSeconds(15);
            string left = "";
            while (DateTime.UtcNow < until)
            {
                left = HttpSend(root, token, "GET", "/api/players", null, null, 5000, out _);
                if (left.IndexOf("Regression ", StringComparison.Ordinal) < 0) break;
                Thread.Sleep(250);
            }

            IdentityResult(left.IndexOf("Regression ", StringComparison.Ordinal) < 0, "player identity live: the made-up players are gone from the map afterwards");
        }
    }

    // 0.13.33: a map ping's label is the name of who sent it. With names hidden on the public map (PublicShowPlayerNames
    // off) the public map gets the ping with an empty label, like /api/players; the shared link and the admin view keep
    // the name. The ping is the game's own ping message (sent here from the admin view's /api/ping under a made-up name),
    // which the map records the same way as a player's. It opens event streams of its own, so it runs last.
    private void CheckLivePingNames(string root, string token)
    {
        object? server = RunningHttpServer();
        string shareToken = server == null ? "" : AccessTools.Property(server.GetType(), "ShareToken").GetValue(server, null) as string ?? "";
        if (server == null || shareToken.Length == 0 || token.Length == 0)
        {
            LiveResult(false, "ping names: the running map and its admin and share tokens are readable");
            return;
        }

        const string sender = "Regression Pinger";
        FieldInfo publicViewField = AccessTools.Field(server.GetType(), "_publicView");
        FieldInfo publicNamesField = AccessTools.Field(server.GetType(), "_publicShowPlayerNames");
        bool publicViewBefore = (bool)publicViewField.GetValue(server);
        bool publicNamesBefore = (bool)publicNamesField.GetValue(server);
        var adminStream = new StreamCapture();
        var sharedStream = new StreamCapture();
        var publicStream = new StreamCapture();
        bool Opened(StreamCapture stream) => stream.Text.StartsWith("retry:", StringComparison.Ordinal);
        string PingIn(StreamCapture stream)
        {
            var match = System.Text.RegularExpressions.Regex.Match(stream.Text, "event: ping\ndata: (\\{[^\\n]*\\})");
            return match.Success ? match.Groups[1].Value : "";
        }

        try
        {
            // the regression map is token-locked; for this check a token-free call is the public map, with names hidden
            publicViewField.SetValue(server, true);
            publicNamesField.SetValue(server, false);
            adminStream.Start(root, token);
            sharedStream.Start(root, shareToken);
            publicStream.Start(root, "");
            DateTime openUntil = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < openUntil && !(Opened(adminStream) && Opened(sharedStream) && Opened(publicStream))) Thread.Sleep(100);
            HttpSend(root, token, "POST", "/api/ping", "{\"x\":40,\"z\":-30,\"label\":\"" + sender + "\"}", null, 5000, out int pingCode);
            DateTime until = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < until && !(PingIn(adminStream).Length > 0 && PingIn(sharedStream).Length > 0 && PingIn(publicStream).Length > 0))
            {
                Thread.Sleep(200);
            }

            adminStream.Stop();
            sharedStream.Stop();
            publicStream.Stop();
            string adminPing = PingIn(adminStream), sharedPing = PingIn(sharedStream), publicPing = PingIn(publicStream);
            LiveResult(Opened(adminStream) && Opened(sharedStream) && Opened(publicStream) && pingCode == 200 &&
                       adminPing.Contains("\"label\":\"" + sender + "\"") && sharedPing.Contains("\"label\":\"" + sender + "\"") &&
                       publicPing.Contains("\"label\":\"\"") && publicStream.Text.IndexOf(sender, StringComparison.Ordinal) < 0,
                "ping names: with names hidden on the public map a ping reaches it with an empty label, and the shared link and the admin view " +
                "keep the sender's name (ping " + pingCode + "; admin " + adminPing + "; shared " + sharedPing + "; public " + publicPing +
                adminStream.Error + sharedStream.Error + publicStream.Error + ")");
        }
        catch (Exception exception)
        {
            LiveResult(false, "ping names: " + exception.GetType().Name + ": " + exception.Message);
        }
        finally
        {
            publicViewField.SetValue(server, publicViewBefore);
            publicNamesField.SetValue(server, publicNamesBefore);
            adminStream.Stop();
            sharedStream.Stop();
            publicStream.Stop();
        }
    }

    // Runs work on the main thread at the start of the next frame and waits for it; an exception there comes back here.
    private bool OnMainThread(Action work, int timeoutMs)
    {
        var done = new ManualResetEvent(false);
        Exception? failure = null;
        lock (_mainWorkLock)
        {
            _mainWork = () =>
            {
                try
                {
                    work();
                }
                catch (Exception exception)
                {
                    failure = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
                }
                finally
                {
                    done.Set();
                }
            };
        }

        if (!done.WaitOne(timeoutMs)) return false;
        if (failure != null) throw new InvalidOperationException("main-thread step: " + failure.GetType().Name + ": " + failure.Message, failure);
        return true;
    }

    // A connection that names its player by the given text, or throws when asked (null).
    private sealed class StandInSocket : ISocket
    {
        private readonly string? _host;
        public StandInSocket(string? host) => _host = host;
        public bool IsConnected() => true;
        public void Send(ZPackage pkg) { }
        public ZPackage Recv() => null!;
        public int GetSendQueueSize() => 0;
        public int GetCurrentSendRate() => 0;
        public bool IsHost() => false;
        public void Dispose() { }
        public bool GotNewData() => false;
        public void Close() { }
        public string GetEndPointString() => "stand-in";
        public void GetAndResetStats(out int totalSent, out int totalRecv) { totalSent = 0; totalRecv = 0; }
        public void GetConnectionQuality(out float localQuality, out float remoteQuality, out int ping, out float outByteSec, out float inByteSec)
        { localQuality = remoteQuality = 1f; ping = 0; outByteSec = inByteSec = 0f; }
        public ISocket Accept() => null!;
        public int GetHostPort() => 0;
        public bool Flush() => true;
        public string GetHostName() => _host ?? throw new ObjectDisposedException("stand-in socket");
        public void VersionMatch() { }
    }

    private static string NewHex(int bytes)
    {
        var data = new byte[bytes];
        using (var random = System.Security.Cryptography.RandomNumberGenerator.Create()) random.GetBytes(data);
        return string.Concat(data.Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
    }

    // 0.13.32: one module's settings-change handler that throws is logged once and the other modules still get the change.
    private void TestSettingsHandlerIsolation()
    {
        var settings = new ValheimOneConfig(Path.Combine(_root, "handler-isolation.cfg"));
        var lines = new List<string>();
        settings.Features.Log = lines.Add;
        int ran = 0;
        settings.Features.EffectiveValuesChanged += () => throw new InvalidOperationException("regression handler fault");
        settings.Features.EffectiveValuesChanged += () => ran++;
        settings.Features.NotifyEffectiveValuesChanged();
        settings.Features.NotifyEffectiveValuesChanged();
        Check(ran == 2, "a throwing settings handler no longer stops the next one (ran " + ran + " of 2)");
        Check(lines.Count == 1 && lines[0].Contains("regression handler fault") && lines[0].Contains("the other modules still took the change"),
            "the throwing handler is logged once, not on every change (" + lines.Count + " lines)");
    }

    // 0.13.32: the version handshake finds every game method before it patches any, so a game build without one of
    // them leaves nothing half-patched and does not take over from the running handshake.
    private void TestHandshakeFindsEveryMethodFirst()
    {
        Func<Type, string, Type[], MethodInfo?> find = VersionHandshake.FindMethod;
        const string id = "com.humangenome.valheimone.regression.handshake";
        var harmony = new Harmony(id);
        object? activeBefore = AccessTools.Field(typeof(VersionHandshake), "_active").GetValue(null);
        try
        {
            VersionHandshake.FindMethod = (type, name, parameters) =>
                name == nameof(ZNet.SendPeriodicData) ? null : find(type, name, parameters);
            var settings = new ValheimOneConfig(Path.Combine(_root, "handshake-missing.cfg"));
            var handshake = new VersionHandshake(settings, new ServerConfig(settings.Features), new ModLogger(Logger));
            bool threw = false;
            try
            {
                handshake.Initialize(harmony);
            }
            catch (MissingMethodException)
            {
                threw = true;
            }

            Check(threw, "a handshake method missing from the game stops the handshake's start with MissingMethodException");
            bool anyOfOurs = Harmony.GetAllPatchedMethods().Any(method =>
                Harmony.GetPatchInfo(method)?.Owners.Contains(id) == true);
            Check(!anyOfOurs, "nothing was patched before the missing method was found");
            Check(ReferenceEquals(AccessTools.Field(typeof(VersionHandshake), "_active").GetValue(null), activeBefore),
                "the running handshake stays the active one");
        }
        finally
        {
            VersionHandshake.FindMethod = find;
            harmony.UnpatchSelf();
        }
    }

    // 0.13.32: when the game declines a save the API answer stays "the game skipped the save" and the server log says why.
    private void TestSaveSkipReason()
    {
        ZoneSystem zoneSystem = ZoneSystem.instance;
        Check(ConsoleBridge.SaveSkipReason() == "reason not known", "with nothing blocking saves the skip reason reads not known");
        bool before = zoneSystem.m_didZoneTest;
        float saveTimer = Game.instance.m_saveTimer;
        try
        {
            zoneSystem.m_didZoneTest = true;
            Check(ConsoleBridge.SaveSkipReason().Contains("location test command"),
                "after the location test command the skip reason names it");
            ConsoleSaveResult result = ConsoleBridge.SaveOnMainThread(new ModLogger(Logger));
            Check(!result.Ok && result.Error == "the game skipped the save", "the API answer for a declined save keeps its words");
        }
        finally
        {
            zoneSystem.m_didZoneTest = before;
            Game.instance.m_saveTimer = saveTimer;
        }
    }

    // 0.13.32: a Discord 429 waits the time Discord asks for before its one retry (it used to ask again at once and drop
    // the batch); a deleted webhook (404) is not retried, is logged once, and gets no more posts until the address changes.
    private void TestDiscordRateLimitAndGoneWebhook()
    {
        var limited = new FakeDiscord(429, 204);
        var worker = new ValheimOne.Discord.DiscordWebhookWorker(new ModLogger(Logger), limited);
        worker.UpdateSettings(new ValheimOne.Discord.DiscordDeliverySettings(true, "https://discord.invalid/api/webhooks/1/regression", "ValheimOne"));
        worker.Start();
        try
        {
            worker.Enqueue(new ValheimOne.Discord.DiscordEventRecord("regression", "rate limit", 0));
            DateTime until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until && limited.Calls.Count < 2) Thread.Sleep(50);
            Thread.Sleep(300);
            double gap = limited.Calls.Count >= 2 ? (limited.Calls[1] - limited.Calls[0]).TotalMilliseconds : -1;
            Check(limited.Calls.Count == 2 && gap >= 900,
                "a Discord 429 is retried once, after the Retry-After it asked for (" + limited.Calls.Count + " posts, " + gap.ToString("0") + " ms apart)");
        }
        finally
        {
            worker.StopAndFlush(500);
        }

        var gone = new FakeDiscord(404);
        var goneWorker = new ValheimOne.Discord.DiscordWebhookWorker(new ModLogger(Logger), gone);
        goneWorker.UpdateSettings(new ValheimOne.Discord.DiscordDeliverySettings(true, "https://discord.invalid/api/webhooks/2/regression", "ValheimOne"));
        goneWorker.Start();
        try
        {
            goneWorker.Enqueue(new ValheimOne.Discord.DiscordEventRecord("regression", "gone 1", 0));
            DateTime until = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < until && gone.Calls.Count < 1) Thread.Sleep(50);
            Thread.Sleep(1500);
            Check(gone.Calls.Count == 1, "a webhook Discord says is gone (404) is not retried (" + gone.Calls.Count + " posts)");
            goneWorker.Enqueue(new ValheimOne.Discord.DiscordEventRecord("regression", "gone 2", 0));
            Thread.Sleep(3000);
            Check(gone.Calls.Count == 1, "later notifications to a gone webhook are dropped without a post (" + gone.Calls.Count + " posts)");
            goneWorker.UpdateSettings(new ValheimOne.Discord.DiscordDeliverySettings(true, "https://discord.invalid/api/webhooks/3/regression", "ValheimOne"));
            goneWorker.Enqueue(new ValheimOne.Discord.DiscordEventRecord("regression", "new address", 0));
            until = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < until && gone.Calls.Count < 2) Thread.Sleep(50);
            Check(gone.Calls.Count == 2, "a new webhook address is tried again (" + gone.Calls.Count + " posts)");
        }
        finally
        {
            goneWorker.StopAndFlush(500);
        }
    }

    // Answers each POST with the next status in the list (the last one repeats); a 429 carries Retry-After: 1.
    private sealed class FakeDiscord : System.Net.Http.HttpMessageHandler
    {
        private readonly int[] _statuses;
        public readonly List<DateTime> Calls = new();

        public FakeDiscord(params int[] statuses) => _statuses = statuses;

        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int status;
            lock (Calls)
            {
                status = _statuses[Math.Min(Calls.Count, _statuses.Length - 1)];
                Calls.Add(DateTime.UtcNow);
            }

            var response = new System.Net.Http.HttpResponseMessage((HttpStatusCode)status);
            if (status == 429) response.Headers.TryAddWithoutValidation("Retry-After", "1");
            return System.Threading.Tasks.Task.FromResult(response);
        }
    }

    // 0.13.32: only the admin view's web pins carry an author (from the host's panel it is the operator's login name);
    // the public map and the shared link get none.
    private void CheckLivePublicPinAuthor()
    {
        object? server = RunningHttpServer();
        if (server == null)
        {
            LiveResult(false, "the running map server is readable for the pin author check");
            return;
        }

        Type type = server.GetType();
        var getStore = (Func<WebPinStore?>)AccessTools.Field(type, "_getWebPinStore").GetValue(server);
        WebPinStore? store = getStore();
        if (store == null)
        {
            LiveResult(false, "the running map has a web pin store for the pin author check");
            return;
        }

        const string author = "regression@example.com";
        if (!store.TryCreate(10f, 20f, WebPinStore.AllowedIcons[0], "regression author pin", author, out WebPinEntry? pin, out string error) || pin == null)
        {
            LiveResult(false, "a web pin can be made for the pin author check (" + error + ")");
            return;
        }

        try
        {
            MethodInfo build = AccessTools.Method(type, "BuildWebPinsJson");
            Type level = AccessTools.Inner(type, "ViewLevel");
            string View(string name) => (string)build.Invoke(server, new object?[] { store, Enum.Parse(level, name), null });
            string publicJson = View("Public");
            LiveResult(publicJson.Contains("\"label\":\"regression author pin\",\"author\":\"\"") && !publicJson.Contains(author),
                "the public view's web pins carry no author");
            string sharedJson = View("Shared");
            LiveResult(sharedJson.Contains("\"label\":\"regression author pin\",\"author\":\"\"") && !sharedJson.Contains(author),
                "the shared link's web pins carry no author either");
            LiveResult(View("Admin").Contains("\"author\":\"" + author + "\""), "the admin view keeps the pin's author");
        }
        finally
        {
            store.TryDelete(pin.Id, author, true, out _);
        }
    }

    // 0.13.32: nothing the shared link or the public map gets names the person who acted from
    // the admin side. Admin-side records are made here with a marker as X-Operator (the panel sends its account name
    // there): a web pin, a chat shout, a save, a console command, a kick and a map ping. Then every shared-view route, the
    // same as the public map (no token, the map opened to the public for this check) and about 12 s of both event streams
    // must not hold the marker, its local part or its random part, in any case. The admin view must (or the check proves
    // nothing). Then the shared link's own pins: only the browser key a pin was made with changes it.
    private void CheckLiveSharedNames(string root, string token)
    {
        object? server = RunningHttpServer();
        if (server == null)
        {
            LiveResult(false, "the running map server is readable for the shared-names check");
            return;
        }

        Type type = server.GetType();
        string shareToken = AccessTools.Property(type, "ShareToken").GetValue(server, null) as string ?? "";
        if (shareToken.Length == 0 || token.Length == 0)
        {
            LiveResult(false, "the regression map has an admin and a share token for the shared-names check");
            return;
        }

        string random = NewHex(6);
        string local = "owner-marker-" + random;
        string marker = local + "@example.com";
        bool Leaks(string text) =>
            text.IndexOf(random, StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf(local, StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;
        var asOwner = new Dictionary<string, string> { ["X-Operator"] = marker };
        FieldInfo publicViewField = AccessTools.Field(type, "_publicView");
        bool publicViewBefore = (bool)publicViewField.GetValue(server);
        var getStore = (Func<WebPinStore?>)AccessTools.Field(type, "_getWebPinStore").GetValue(server);
        WebPinStore? store = getStore();
        var sharedStream = new StreamCapture();
        var publicStream = new StreamCapture();
        var adminStream = new StreamCapture();
        var cleanup = new List<string>();
        try
        {
            if (store == null)
            {
                LiveResult(false, "the running map has a web pin store for the shared-names check");
                return;
            }

            // the regression map is token-locked; for this check a token-free call is the public map
            publicViewField.SetValue(server, true);
            DateTime streamsOpened = DateTime.UtcNow;
            sharedStream.Start(root, shareToken);
            publicStream.Start(root, "");
            adminStream.Start(root, token);
            DateTime openUntil = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < openUntil &&
                   !(sharedStream.Text.StartsWith("retry:", StringComparison.Ordinal) &&
                     publicStream.Text.StartsWith("retry:", StringComparison.Ordinal) &&
                     adminStream.Text.StartsWith("retry:", StringComparison.Ordinal)))
            {
                Thread.Sleep(100);
            }

            LiveResult(sharedStream.Text.StartsWith("retry:", StringComparison.Ordinal) && publicStream.Text.StartsWith("retry:", StringComparison.Ordinal) &&
                       adminStream.Text.StartsWith("retry:", StringComparison.Ordinal),
                "shared names: the shared, public and admin event streams are open before the admin records are made (" +
                sharedStream.Error + publicStream.Error + adminStream.Error + "; " + sharedStream.Text.Length + "/" + publicStream.Text.Length + "/" +
                adminStream.Text.Length + " bytes)");

            string keyA = NewHex(16), keyB = NewHex(16);
            string adminPin = PinWrite(root, token, "POST", "/api/webpins", "{\"x\":30,\"z\":40,\"icon\":\"pin\",\"label\":\"owner pin\"}",
                new Dictionary<string, string> { ["X-Operator"] = marker, ["X-Pin-Editor"] = keyA }, out int pinCode);
            string adminPinId = JsonString(adminPin, "id");
            if (adminPinId.Length > 0) cleanup.Add(adminPinId);
            HttpSend(root, token, "POST", "/api/admin/chat", "{\"text\":\"regression shout\"}", asOwner, 5000, out int chatCode);
            HttpSend(root, token, "POST", "/api/admin/save?wait=60", "", asOwner, 90000, out int saveCode);
            HttpSend(root, token, "POST", "/api/console/exec", "{\"command\":\"vo help\"}", asOwner, 10000, out int execCode);
            HttpSend(root, token, "POST", "/api/admin/kick", "{\"player\":\"nobody-" + NewHex(4) + "\"}", asOwner, 10000, out int kickCode);
            HttpSend(root, token, "POST", "/api/ping", "{\"x\":0,\"z\":0}", asOwner, 5000, out int pingCode);
            // a join, for the Steam ID rule (no player can join this harness)
            const long steamId = 76561190000012345L;
            RunningActivityLog().RecordPlayerJoin("Regression Viking", steamId);
            LiveResult(pinCode == 200 && adminPinId.Length > 0 && chatCode == 200 && saveCode == 200 && execCode == 200 && kickCode == 200 && pingCode == 200,
                "shared names: admin records made with the marker as the operator (pin " + pinCode + ", shout " + chatCode + ", save " + saveCode +
                ", console " + execCode + ", kick " + kickCode + ", ping " + pingCode + ")");

            // the admin view names the operator: without this the checks below prove nothing
            string adminPins = HttpSend(root, token, "GET", "/api/webpins", null, null, 5000, out _);
            string adminActivity = HttpSend(root, token, "GET", "/api/activity", null, null, 5000, out _);
            int adminActions = CountOccurrences(adminActivity, "\"type\":\"admin.action\"");
            LiveResult(adminPins.Contains("\"author\":\"" + local) && adminActivity.Contains("\"operator\":\"" + marker + "\"") && adminActions >= 4 &&
                       adminActivity.Contains("\"type\":\"admin.command\"") && adminActivity.Contains("\"steamId\":\"" + steamId + "\""),
                "shared names: the admin view's pins and activity carry the marker (" + adminActions + " admin actions) and the join's Steam ID");

            string firstDungeon = JsonString(HttpSend(root, token, "GET", "/api/dungeons", null, null, 10000, out _), "id");
            string firstFrame = JsonNumber(HttpSend(root, token, "GET", "/api/timelapse", null, null, 10000, out _), "t");
            var routes = new List<string>
            {
                "/", "/api/status", "/api/players", "/api/pois", "/api/pins", "/api/webpins", "/api/activity", "/api/chat",
                "/api/heatmap", "/api/heatmap?window=7d", "/api/timelapse", "/api/timelapse/frame?t=" + (firstFrame.Length > 0 ? firstFrame : "0"),
                "/api/leaderboard", "/api/dungeons", "/api/entities", "/api/regions", "/api/height?x=0&z=0", "/api/trail",
                "/api/stats/objects", "/api/embed",
            };
            if (firstDungeon.Length > 0) routes.Add("/api/dungeons/" + Uri.EscapeDataString(firstDungeon));
            foreach ((string view, string viewToken) in new[] { ("shared", shareToken), ("public", "") })
            {
                var leaked = new List<string>();
                var codes = new List<string>();
                foreach (string route in routes)
                {
                    string body = HttpSend(root, viewToken, "GET", route, null, null, 15000, out int code);
                    codes.Add(route + " " + code);
                    if (Leaks(body)) leaked.Add(route);
                }

                // the shared link's pin reads with a key, too
                if (view == "shared")
                {
                    string keyed = HttpSend(root, viewToken, "GET", "/api/webpins", null, new Dictionary<string, string> { ["X-Pin-Editor"] = keyA }, 5000, out int keyedCode);
                    codes.Add("/api/webpins (key) " + keyedCode);
                    if (Leaks(keyed)) leaked.Add("/api/webpins (key)");
                }

                LiveResult(leaked.Count == 0, "shared names: no " + view + " answer holds the marker (" + string.Join(", ", codes) + ")" +
                                              (leaked.Count > 0 ? " LEAKED IN " + string.Join(", ", leaked) : ""));
            }

            string sharedPins = HttpSend(root, shareToken, "GET", "/api/webpins", null, null, 5000, out int sharedPinsCode);
            LiveResult(sharedPinsCode == 200 && sharedPins.Contains("\"label\":\"owner pin\",\"author\":\"\""), "shared names: the shared link sees the owner's pin, without an author");
            string sharedActivity = HttpSend(root, shareToken, "GET", "/api/activity", null, null, 5000, out int sharedActivityCode);
            LiveResult(sharedActivityCode == 200 && sharedActivity.IndexOf("\"type\":\"admin.", StringComparison.Ordinal) < 0 &&
                       sharedActivity.Contains("\"type\":\"player.join\",\"data\":{\"name\":\"Regression Viking\"}") &&
                       sharedActivity.IndexOf(steamId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal) < 0,
                "shared names: the shared link's activity has no admin entries and its join no Steam ID");
            // the public view and the public webpins (served when PublicWebPins is on) are built the same way
            MethodInfo build = AccessTools.Method(type, "BuildWebPinsJson");
            object publicLevel = Enum.Parse(AccessTools.Inner(type, "ViewLevel"), "Public");
            string publicPins = (string)build.Invoke(server, new object?[] { store, publicLevel, WebPinStore.EditorKeyHash(keyA) });
            LiveResult(publicPins.Contains("\"label\":\"owner pin\",\"author\":\"\"") && !Leaks(publicPins) && !publicPins.Contains("\"own\":true"),
                "shared names: the public map's web pins (PublicWebPins on) carry no author and own nothing");

            // the shared link's own pins
            CheckLiveSharedPinKeys(root, token, shareToken, store, keyA, keyB, adminPinId, marker, cleanup);

            // about 12 s of the streams, every admin record and pin change above inside it
            int wait = 12000 - (int)(DateTime.UtcNow - streamsOpened).TotalMilliseconds;
            if (wait > 0) Thread.Sleep(wait);
            sharedStream.Stop();
            publicStream.Stop();
            adminStream.Stop();
            string sharedText = sharedStream.Text, publicText = publicStream.Text, adminText = adminStream.Text;
            LiveResult(CountOccurrences(adminText, "\"type\":\"admin.action\"") >= 4 && adminText.Contains(marker),
                "shared names: the admin event stream carried the admin actions with the marker (" + adminText.Length + " bytes)");
            LiveResult(!Leaks(sharedText) && sharedText.Contains("event: webpins") && sharedText.Contains("event: activity") &&
                       sharedText.Contains("Regression Viking") && sharedText.IndexOf("\"type\":\"admin.", StringComparison.Ordinal) < 0 &&
                       sharedText.IndexOf(steamId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal) < 0,
                "shared names: " + (DateTime.UtcNow - streamsOpened).TotalSeconds.ToString("0") + " s of the shared event stream: pin changes and the join, " +
                "no marker, no admin entry, no Steam ID (" + sharedText.Length + " bytes)");
            LiveResult(!Leaks(publicText) && publicText.StartsWith("retry:", StringComparison.Ordinal) && publicText.IndexOf("event: activity", StringComparison.Ordinal) < 0,
                "shared names: the public event stream holds no marker and no activity (" + publicText.Length + " bytes)");
        }
        catch (Exception exception)
        {
            LiveResult(false, "shared names: " + exception.GetType().Name + ": " + exception.Message);
        }
        finally
        {
            publicViewField.SetValue(server, publicViewBefore);
            sharedStream.Stop();
            publicStream.Stop();
            adminStream.Stop();
            foreach (string id in cleanup)
            {
                store?.TryDelete(id, null, true, out _);
            }
        }
    }

    private void CheckLiveSharedPinKeys(
        string root,
        string token,
        string shareToken,
        WebPinStore store,
        string keyA,
        string keyB,
        string adminPinId,
        string marker,
        List<string> cleanup)
    {
        Dictionary<string, string> As(string? key, string name = "Shared Viking")
        {
            var headers = new Dictionary<string, string> { ["X-Operator"] = name };
            if (key != null) headers["X-Pin-Editor"] = key;
            return headers;
        }

        string Read(string? key) => HttpSend(root, shareToken, "GET", "/api/webpins", null, key == null ? null : As(key), 5000, out _);
        string listed = Read(null);
        if (!listed.Contains("\"sharedEditing\":true"))
        {
            LiveResult(false, "shared pin keys: the regression map has shared pin editing on (" + listed + ")");
            return;
        }

        string created = PinWrite(root, shareToken, "POST", "/api/webpins",
            "{\"x\":50,\"z\":60,\"icon\":\"pin\",\"label\":\"shared pin\",\"author\":\"Shared Viking\"}", As(keyA), out int createCode);
        string id = JsonString(created, "id");
        if (id.Length > 0) cleanup.Add(id);
        LiveResult(createCode == 200 && id.Length > 0 && created.Contains("\"author\":\"\"") && created.Contains("\"own\":true"),
            "shared pin keys: a shared pin made with key A answers own, without an author (HTTP " + createCode + ")");
        LiveResult(PinOwn(Read(keyA), id) == "true" && PinOwn(Read(keyB), id) == "false" && PinOwn(Read(null), id) == "false",
            "shared pin keys: key A reads its pin as own; key B and no key do not");
        LiveResult(store.IsEditor(id, WebPinStore.EditorKeyHash(keyA)) && !store.IsEditor(id, WebPinStore.EditorKeyHash(keyB)),
            "shared pin keys: the store keeps key A's hash on the pin");

        PinWrite(root, shareToken, "PATCH", "/api/webpins/" + id, "{\"label\":\"by B\"}", As(keyB), out int patchB);
        PinWrite(root, shareToken, "PATCH", "/api/webpins/" + id, "{\"label\":\"by nobody\"}", As(null), out int patchNone);
        PinWrite(root, shareToken, "PATCH", "/api/webpins/" + id, "{\"label\":\"by A upper\"}", As(keyA.ToUpperInvariant()), out int patchUpper);
        LiveResult(patchB == 403 && patchNone == 403 && patchUpper == 403,
            "shared pin keys: key B, no key and key A in capitals cannot change it (" + patchB + ", " + patchNone + ", " + patchUpper + ")");
        string patched = PinWrite(root, shareToken, "PATCH", "/api/webpins/" + id, "{\"label\":\"by A\"}", As(keyA), out int patchA);
        LiveResult(patchA == 200 && patched.Contains("\"label\":\"by A\"") && patched.Contains("\"own\":true") && patched.Contains("\"author\":\"\""),
            "shared pin keys: key A changes it (HTTP " + patchA + ")");

        // the owner's pin (placed from the admin view, which sent key A too): never own, never changed from the shared link,
        // also not by typing the owner's name (before 0.13.32 that name was the whole check)
        PinWrite(root, shareToken, "PATCH", "/api/webpins/" + adminPinId, "{\"label\":\"hijack\"}", As(keyA), out int adminPatch);
        PinWrite(root, shareToken, "DELETE", "/api/webpins/" + adminPinId, null, As(keyA), out int adminDelete);
        PinWrite(root, shareToken, "PATCH", "/api/webpins/" + adminPinId, "{\"label\":\"hijack\"}", As(null, marker.Substring(0, 32)), out int adminByName);
        LiveResult(PinOwn(Read(keyA), adminPinId) == "false" && !store.IsEditor(adminPinId, WebPinStore.EditorKeyHash(keyA)) &&
                   adminPatch == 403 && adminDelete == 403 && adminByName == 403,
            "shared pin keys: the admin pin is never own, and the shared link cannot change or delete it, by key or by the owner's name (" +
            adminPatch + ", " + adminDelete + ", " + adminByName + ")");

        // a pin from before 0.13.32 has no key: only the admin view changes it
        if (store.TryCreate(70f, 80f, WebPinStore.AllowedIcons[0], "old pin", "Shared Viking", out WebPinEntry? old, out _) && old != null)
        {
            cleanup.Add(old.Id);
            PinWrite(root, shareToken, "PATCH", "/api/webpins/" + old.Id, "{\"label\":\"x\"}", As(keyA), out int oldShared);
            PinWrite(root, token, "PATCH", "/api/webpins/" + old.Id, "{\"label\":\"old by admin\"}", new Dictionary<string, string> { ["X-Operator"] = marker }, out int oldAdmin);
            LiveResult(oldShared == 403 && oldAdmin == 200 && PinOwn(Read(keyA), old.Id) == "false",
                "shared pin keys: a pin without a key changes from the admin view only (" + oldShared + ", " + oldAdmin + ")");
        }
        else
        {
            LiveResult(false, "shared pin keys: an old-style pin can be made");
        }

        PinWrite(root, shareToken, "DELETE", "/api/webpins/" + id, null, As(keyB), out int deleteB);
        PinWrite(root, shareToken, "DELETE", "/api/webpins/" + id, null, As(null), out int deleteNone);
        PinWrite(root, shareToken, "DELETE", "/api/webpins/" + id, null, As(keyA), out int deleteA);
        LiveResult(deleteB == 403 && deleteNone == 403 && deleteA == 200 && PinOwn(Read(keyA), id) == null,
            "shared pin keys: key B and no key cannot delete it; key A does (" + deleteB + ", " + deleteNone + ", " + deleteA + ")");
    }

    // web pin writes are limited to 5 a second from one address
    private static string PinWrite(string root, string token, string method, string path, string? body, Dictionary<string, string>? headers, out int code)
    {
        Thread.Sleep(250);
        return HttpSend(root, token, method, path, body, headers, 5000, out code);
    }

    private static string HttpSend(string root, string token, string method, string path, string? body, Dictionary<string, string>? headers, int timeoutMs, out int code)
    {
        var request = (HttpWebRequest)WebRequest.Create(root + path);
        request.Method = method;
        if (token.Length > 0) request.Headers["X-LiveMap-Token"] = token;
        if (headers != null)
        {
            foreach (KeyValuePair<string, string> header in headers) request.Headers[header.Key] = header.Value;
        }

        request.Timeout = timeoutMs;
        request.ReadWriteTimeout = timeoutMs;
        request.KeepAlive = false;
        // three event streams stay open meanwhile; .NET allows two connections to one host unless told otherwise
        request.ServicePoint.ConnectionLimit = Math.Max(request.ServicePoint.ConnectionLimit, 16);
        if (method != "GET")
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(body ?? "");
            request.ContentType = "application/json";
            request.ContentLength = bytes.Length;
            if (bytes.Length > 0)
            {
                using Stream stream = request.GetRequestStream();
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        try
        {
            using var response = (HttpWebResponse)request.GetResponse();
            code = (int)response.StatusCode;
            using var reader = new StreamReader(response.GetResponseStream(), System.Text.Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (WebException exception) when (exception.Response is HttpWebResponse refused)
        {
            code = (int)refused.StatusCode;
            using var reader = new StreamReader(refused.GetResponseStream(), System.Text.Encoding.UTF8);
            string text = reader.ReadToEnd();
            refused.Close();
            return text;
        }
    }

    private static string JsonString(string json, string name)
    {
        var match = System.Text.RegularExpressions.Regex.Match(json, "\"" + name + "\":\"([^\"]*)\"");
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string JsonNumber(string json, string name)
    {
        var match = System.Text.RegularExpressions.Regex.Match(json, "\"" + name + "\":([0-9]+)");
        return match.Success ? match.Groups[1].Value : "";
    }

    // "true" / "false" for the pin with this id in a /api/webpins answer, null when it is not there
    private static string? PinOwn(string json, string id)
    {
        var match = System.Text.RegularExpressions.Regex.Match(json, "\\{\"id\":\"" + id + "\"[^{}]*\"own\":(true|false)\\}");
        return match.Success ? match.Groups[1].Value : null;
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        for (int index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    // one /api/events stream read on its own thread until Stop
    private sealed class StreamCapture
    {
        private readonly System.Text.StringBuilder _text = new();
        private volatile HttpWebRequest? _request;
        private volatile bool _stopping;
        private Thread? _thread;

        public string Text
        {
            get { lock (_text) return _text.ToString(); }
        }

        public string Error { get; private set; } = "";

        public void Start(string root, string token)
        {
            _thread = new Thread(() =>
            {
                try
                {
                    var request = (HttpWebRequest)WebRequest.Create(root + "/api/events");
                    if (token.Length > 0) request.Headers["X-LiveMap-Token"] = token;
                    request.Timeout = 10000;
                    request.ReadWriteTimeout = 30000;
                    request.KeepAlive = false;
                    request.ServicePoint.ConnectionLimit = Math.Max(request.ServicePoint.ConnectionLimit, 16);
                    _request = request;
                    using var response = (HttpWebResponse)request.GetResponse();
                    using Stream stream = response.GetResponseStream();
                    var buffer = new byte[4096];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        // event text is ASCII JSON (the names here are ASCII too), so a split character cannot matter
                        string chunk = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
                        lock (_text) _text.Append(chunk);
                    }
                }
                catch (Exception exception)
                {
                    // Stop aborts the request; anything else is reported by the caller's check
                    if (!_stopping) Error = exception.GetType().Name + ": " + exception.Message;
                }
            }) { IsBackground = true, Name = "vo-regression-stream" };
            _thread.Start();
        }

        public void Stop()
        {
            _stopping = true;
            try { _request?.Abort(); } catch (Exception) { }
            _thread?.Join(5000);
        }
    }

    private void CheckLiveSummary()
    {
        World? world = ZNet.World;
        if (world == null)
        {
            LiveResult(false, "the running world is readable for the live summary check");
            return;
        }

        string path = WorldSaveSummary.SummaryPath(SaveSystem.GetWorldsSaveRootPath(world.m_fileSource), world.m_worldName);
        long since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 600000L;
        string text = "";
        DateTime until = DateTime.UtcNow.AddSeconds(150);
        while (DateTime.UtcNow < until)
        {
            text = File.Exists(path) ? File.ReadAllText(path) : "";
            var match = System.Text.RegularExpressions.Regex.Match(text, "\"savedUnixMs\":([0-9]+)");
            if (match.Success && long.Parse(match.Groups[1].Value) == WorldSavePatch.LastSavedUnixMs && WorldSavePatch.LastSavedUnixMs > since) break;
            Thread.Sleep(2000);
        }

        LiveResult(text.StartsWith("{\"worldName\":\"" + world.m_name + "\",\"seedName\":\"" + world.m_seedName + "\",\"day\":", StringComparison.Ordinal) &&
                   text.Contains("\"savedUnixMs\":" + WorldSavePatch.LastSavedUnixMs + ","),
            "a real save of the running world leaves its summary beside the world (" + Path.GetFileName(path) + ")");
    }

    // 0.13.28: a failed crossplay login on a dedicated server is retried after 5-20 s, at most 5 times since the last
    // success; a banned account is not; then the game's own failure path runs.
    private void TestPlayFabRetryPolicy()
    {
        Check(PlayFabLoginRetry.ShouldRetry("APIClientRequestRateLimitExceeded", 0), "a throttled login is retried");
        Check(PlayFabLoginRetry.ShouldRetry(null, 0), "a failure with no error object is retried");
        Check(PlayFabLoginRetry.ShouldRetry("ConnectionError", 4), "a network failure is retried, up to the 5th retry");
        Check(!PlayFabLoginRetry.ShouldRetry("ConnectionError", 5), "after 5 retries the game's own failure path runs");
        Check(!PlayFabLoginRetry.ShouldRetry("AccountBanned", 0), "a banned account is not retried");
        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < 400; i++) { float d = PlayFabLoginRetry.NextDelay(); min = Math.Min(min, d); max = Math.Max(max, d); }
        Check(min >= 5f && max <= 20f && max - min > 5f, "retry waits are random between 5 and 20 s (" + min.ToString("0.0") + "-" + max.ToString("0.0") + ")");
        object error = NewPlayFabError("APIClientRequestRateLimitExceeded", "The client has exceeded the maximum API request rate and is being throttled");
        Check(PlayFabLoginRetry.ErrorCode(error) == "APIClientRequestRateLimitExceeded", "the error code is read from PlayFab's error object");
        Check(PlayFabLoginRetry.ErrorMessage(error).StartsWith("The client has exceeded", StringComparison.Ordinal), "the error message is read for the log line");
        Check(PlayFabLoginRetry.ErrorCode(null) == null && PlayFabLoginRetry.ErrorMessage(null) == "no error details", "no error object reads as no details");
        Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(PlayFabManager), "OnLoginFailure"))?.Prefixes.Count > 0, "the login failure handler is patched on the dedicated server");
    }

    // Page headers: every answer the map's HTTP server gives says X-Content-Type-Options: nosniff and carries a
    // Content-Security-Policy. The map page gets its own (default-src 'none', then only what the page uses; the owner's
    // page also refuses every frame), every other answer the resource policy. One answer of each kind: the page for the
    // owner, the shared link and no token, the embed fragment, each asset type (plain, gzipped and not modified), data,
    // pictures, the live feed, refusals, a missing route and a write route.
    private void CheckLivePageHeaders(string root, string token)
    {
        const string pagePolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
                                  "font-src 'self'; connect-src 'self'; form-action 'none'; base-uri 'none'";
        const string resourcePolicy = "default-src 'none'; sandbox";
        // read through reflection, so this check also runs (and fails) against a build without them
        string resourceConstant = AccessTools.Field(typeof(LiveMapHttpServer), "ResourcePolicy")?.GetValue(null) as string ?? "(none)";
        LiveResult(resourceConstant == resourcePolicy, "page headers: the resource policy is '" + resourceConstant + "'");
        MethodInfo? builder = AccessTools.Method(typeof(LiveMapHttpServer), "BuildPagePolicy", new[] { typeof(string) });
        string Build(string html) => builder?.Invoke(null, new object[] { html }) as string ?? "(no page policy builder)";

        // the policy's script list: an inline block is allowed by the SHA-256 of its text as the browser reads it
        // (CRLF and a lone CR read as LF), each block once; a script with a src adds nothing
        string built = Build("<p></p><script>window.a=1;</script><script src=\"/assets/app.js\"></script>" +
                             "<SCRIPT type=\"text/javascript\">\r\nwindow.b=2;\r</SCRIPT ><script>window.a=1;</script>");
        LiveResult(built == pagePolicy.Replace("script-src 'self';",
                       "script-src 'self' 'sha256-pTDr/aZMZ2wIdZZPWJ65jdoRkuAFFEfh4AOhmOzypnU=' 'sha256-s8MNeoju+IQ6L78ThPr540JsY0s3a2STAFJzWW3QuoQ=';"),
            "page headers: an inline script is allowed by its own hash, once, CRLF read as LF (" + built + ")");
        LiveResult(Build("<script src=\"/assets/leaflet.js\" defer></script><style>p{}</style>") == pagePolicy,
            "page headers: a page with only scripts from the server and a style block gets the plain page policy");

        object? server = RunningHttpServer();
        string shareToken = server == null ? "" : AccessTools.Property(server.GetType(), "ShareToken").GetValue(server, null) as string ?? "";
        LiveResult(shareToken.Length > 0 && token.Length > 0, "page headers: the running map's admin and share tokens are readable");

        // the owner's page carries the Console and the Codex: no other site may frame it (CSP frame-ancestors, and
        // X-Frame-Options for browsers without it); the shared and public pages and every other answer send neither
        int pageCode = HeaderProbe(root, token, "GET", "/", null, false, out WebHeaderCollection pageHeaders, out string pageType);
        PageHeaderResult("the map page for the owner", pageCode, pageType, pageHeaders, pageCode == 200 && pageType.StartsWith("text/html", StringComparison.Ordinal),
            pagePolicy + "; frame-ancestors 'none'", "DENY");
        int sharedCode = HeaderProbe(root, shareToken, "GET", "/", null, false, out WebHeaderCollection sharedHeaders, out string sharedType);
        PageHeaderResult("the map page for the shared link", sharedCode, sharedType, sharedHeaders, sharedCode == 200 && sharedType.StartsWith("text/html", StringComparison.Ordinal), pagePolicy);
        // without a token the page is the public map when the public view is on, else a refusal
        int publicCode = HeaderProbe(root, "", "GET", "/", null, false, out WebHeaderCollection publicHeaders, out string publicType);
        PageHeaderResult("the map address without a token", publicCode, publicType, publicHeaders, publicCode == 200 || publicCode == 401,
            publicCode == 200 ? pagePolicy : resourcePolicy);

        int scriptCode = HeaderProbe(root, token, "GET", "/assets/app.js", null, false, out WebHeaderCollection scriptHeaders, out string scriptType);
        string etag = scriptHeaders["ETag"] ?? "";
        var probes = new List<(string Name, string Path, string Token, string Method, Dictionary<string, string>? Headers, bool Stream, int[] Codes)>
        {
            ("the embed fragment", "/api/embed", token, "GET", null, false, new[] { 200 }),
            ("the favicon", "/favicon.ico", token, "GET", null, false, new[] { 200 }),
            ("a script, gzipped", "/assets/app.js", token, "GET", new Dictionary<string, string> { ["Accept-Encoding"] = "gzip" }, false, new[] { 200 }),
            ("a script, not modified", "/assets/app.js", token, "GET", new Dictionary<string, string> { ["If-None-Match"] = etag }, false, new[] { 304 }),
            ("a style sheet", "/assets/app.css", token, "GET", null, false, new[] { 200 }),
            ("a picture asset", "/assets/icon-192.png", token, "GET", null, false, new[] { 200 }),
            ("a font", "/assets/metamorphous-v22-latin-regular.woff2", token, "GET", null, false, new[] { 200 }),
            ("a text asset", "/assets/OFL-Metamorphous.txt", token, "GET", null, false, new[] { 200 }),
            ("a missing asset", "/assets/missing.js", token, "GET", null, false, new[] { 404 }),
            ("the status", "/api/status", token, "GET", null, false, new[] { 200 }),
            ("the item catalog, gzipped", "/api/catalog", token, "GET", new Dictionary<string, string> { ["Accept-Encoding"] = "gzip" }, false, new[] { 200 }),
            // a picture not drawn yet answers 404: the headers count either way
            ("a map tile", "/tiles/0/0-0.png", token, "GET", null, false, new[] { 200, 404 }),
            ("the base picture", "/base.png", token, "GET", null, false, new[] { 200, 404 }),
            ("the fog picture", "/fog.png", token, "GET", null, false, new[] { 200, 404 }),
            ("the live feed", "/api/events", token, "GET", null, true, new[] { 200 }),
            // the console always wants the owner's token, also while the public view is on
            ("a refusal without a token", "/api/console/meta", "", "GET", null, false, new[] { 401 }),
            ("a missing route", "/no-such-route", token, "GET", null, false, new[] { 404 }),
            ("a write route", "/api/webpins/no-such-pin", token, "PATCH", null, false, new[] { 400, 403, 404, 503 }),
        };
        PageHeaderResult("a script", scriptCode, scriptType, scriptHeaders, scriptCode == 200 && etag.Length > 0, resourcePolicy);
        foreach (var probe in probes)
        {
            int code = HeaderProbe(root, probe.Token, probe.Method, probe.Path, probe.Headers, probe.Stream, out WebHeaderCollection headers, out string type);
            PageHeaderResult(probe.Name, code, type, headers, Array.IndexOf(probe.Codes, code) >= 0, resourcePolicy);
        }
    }

    private void PageHeaderResult(string name, int code, string type, WebHeaderCollection headers, bool answered, string policy, string frameOptions = "(none)")
    {
        string noSniff = headers["X-Content-Type-Options"] ?? "(none)";
        string csp = headers["Content-Security-Policy"] ?? "(none)";
        string frames = headers["X-Frame-Options"] ?? "(none)";
        bool right = noSniff == "nosniff" && csp == policy && frames == frameOptions;
        LiveResult(answered && right,
            "page headers: " + name + " (HTTP " + code + ", " + (type.Length > 0 ? type : "no type") + ") says nosniff and carries " +
            (policy.EndsWith("frame-ancestors 'none'", StringComparison.Ordinal) ? "the owner page policy" :
                policy.StartsWith("default-src 'none'; script-src", StringComparison.Ordinal) ? "the page policy" : "the resource policy") +
            (frameOptions == "(none)" ? ", no X-Frame-Options" : ", X-Frame-Options " + frameOptions) +
            (right ? "" : " (X-Content-Type-Options: " + noSniff + "; Content-Security-Policy: " + csp + "; X-Frame-Options: " + frames + ")"));
    }

    // One request; the answer's code, headers and type. A live feed is closed as soon as its headers are in.
    private static int HeaderProbe(string root, string token, string method, string path, Dictionary<string, string>? headers, bool stream,
        out WebHeaderCollection responseHeaders, out string contentType)
    {
        var request = (HttpWebRequest)WebRequest.Create(root + path);
        request.Method = method;
        if (token.Length > 0) request.Headers["X-LiveMap-Token"] = token;
        if (headers != null)
        {
            foreach (KeyValuePair<string, string> header in headers) request.Headers[header.Key] = header.Value;
        }

        request.Timeout = 15000;
        request.ReadWriteTimeout = 15000;
        request.KeepAlive = false;
        request.ServicePoint.ConnectionLimit = Math.Max(request.ServicePoint.ConnectionLimit, 16);
        if (method != "GET")
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes("{}");
            request.ContentType = "application/json";
            request.ContentLength = bytes.Length;
            using Stream body = request.GetRequestStream();
            body.Write(bytes, 0, bytes.Length);
        }

        try
        {
            var response = (HttpWebResponse)request.GetResponse();
            responseHeaders = response.Headers;
            contentType = response.ContentType ?? "";
            int code = (int)response.StatusCode;
            if (stream)
            {
                request.Abort();
            }
            else
            {
                response.Close();
            }

            return code;
        }
        catch (WebException exception) when (exception.Response is HttpWebResponse refused)
        {
            responseHeaders = refused.Headers;
            contentType = refused.ContentType ?? "";
            int code = (int)refused.StatusCode;
            refused.Close();
            return code;
        }
    }

    private void LiveResult(bool ok, string name)
    {
        lock (_liveResults) _liveResults.Add((ok, name));
    }

    private void RunLiveEventStreamChecks()
    {
        try
        {
            string root = Environment.GetEnvironmentVariable("CONSOLE_PROBE_URL") ?? "http://127.0.0.1:24583";
            string token = Environment.GetEnvironmentVariable("CONSOLE_PROBE_TOKEN") ?? "";
            DateTime deadline = DateTime.UtcNow.AddSeconds(180);
            EventStreamSlots? slots = null;
            while (DateTime.UtcNow < deadline)
            {
                slots = RunningEventStreamSlots();
                if (slots != null && StatusAnswers(root, token)) break;
                slots = null;
                Thread.Sleep(200);
            }

            if (slots == null)
            {
                LiveResult(false, "the live map answered for the event-stream check");
                return;
            }

            if (_playFabFailures > 0)
            {
                // the forced throttle: the server must stay up, retry N times, then log in for real
                DateTime loginDeadline = DateTime.UtcNow.AddSeconds(150);
                while (DateTime.UtcNow < loginDeadline && !(PlayFabManager.IsLoggedIn && PlayFabLoginRetry.TotalRetries >= Math.Min(_playFabFailures, PlayFabLoginRetry.MaxRetries)))
                {
                    Thread.Sleep(500);
                }
                LiveResult(_playFabFailures <= PlayFabLoginRetry.MaxRetries && PlayFabManager.IsLoggedIn && PlayFabLoginRetry.TotalRetries == _playFabFailures && PlayFabLoginRetry.RetriesSinceSuccess == 0,
                    "after " + _playFabFailures + " throttled PlayFab logins the server retried " + PlayFabLoginRetry.TotalRetries + " times and logged in (logged in: " + PlayFabManager.IsLoggedIn + ")");
            }

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VALHEIMONE_RELAY_KEY")))
            {
                // StatusAnswers above sends no relay key: reaching here proves a loopback caller is still served.
                LiveResult(true, "with a relay key set, the machine's own call (loopback, no key) is still served");
            }

            CheckLiveSeed(root, token);
            CheckLiveDoctor(root, token);
            CheckLiveSave(root, token);
            CheckLiveCensus(root, token);
            CheckLiveSummary();
            CheckLivePublicPinAuthor();
            CheckLivePlayerIdentity(root, token);
            CheckLivePageHeaders(root, token);

            int publicTaken = FillSlots(slots, EventStreamView.Public);
            int sharedTaken = FillSlots(slots, EventStreamView.Shared);
            try
            {
                LiveResult(publicTaken == EventStreamSlots.PublicLimit && sharedTaken == EventStreamSlots.SharedLimit,
                    "the running map's public and shared slots fill at 2 and 3");
                int code = OpenEventStream(root, token, out string first);
                LiveResult(code == 200 && first.StartsWith("retry:", StringComparison.Ordinal),
                    "with every public and shared slot taken, the owner's map still gets its live stream (HTTP " + code + ")");
            }
            finally
            {
                for (int i = 0; i < publicTaken; i++) slots.Release(EventStreamView.Public);
                for (int i = 0; i < sharedTaken; i++) slots.Release(EventStreamView.Shared);
            }

            // The owner's stream just above keeps its admin slot until the server notices the closed connection (at
            // its next write, up to a heartbeat later). Fill the admin slots only once all of them are free, or that
            // late release lands between the fill and the extra stream and the extra stream is served.
            int adminTaken = 0;
            DateTime fillUntil = DateTime.UtcNow.AddSeconds(45);
            while (true)
            {
                adminTaken = FillSlots(slots, EventStreamView.Admin);
                if (adminTaken == EventStreamSlots.AdminLimit || DateTime.UtcNow >= fillUntil) break;
                for (int i = 0; i < adminTaken; i++) slots.Release(EventStreamView.Admin);
                adminTaken = 0;
                Thread.Sleep(250);
            }

            try
            {
                LiveResult(adminTaken == EventStreamSlots.AdminLimit,
                    "the running map's admin slots fill at " + EventStreamSlots.AdminLimit + " once the owner's stream above has let go (" + adminTaken + ")");
                int code = OpenEventStream(root, token, out _);
                LiveResult(code == 409, "with every admin slot taken, one more admin stream is told to keep polling (HTTP " + code + ")");
            }
            finally
            {
                for (int i = 0; i < adminTaken; i++) slots.Release(EventStreamView.Admin);
            }

            // last: it opens streams of its own, after the slot checks above have let every slot go
            CheckLiveSharedNames(root, token);
            // after it, for the same reason (one public stream each; the public map has two)
            CheckLivePingNames(root, token);
        }
        catch (Exception exception)
        {
            LiveResult(false, "live event-stream check: " + exception.GetType().Name + ": " + exception.Message);
        }
        finally
        {
            _liveDone = true;
        }
    }

    private static int FillSlots(EventStreamSlots slots, EventStreamView view)
    {
        int taken = 0;
        while (taken < 50 && slots.TryAcquire(view)) taken++;
        return taken;
    }

    // Plain reference reads only: this runs off the main thread.
    private static EventStreamSlots? RunningEventStreamSlots()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        if (behaviour is null) return null;
        object? server = AccessTools.Field(behaviourType, "_httpServer").GetValue(behaviour);
        return server is null ? null : AccessTools.Field(server.GetType(), "_eventStreams").GetValue(server) as EventStreamSlots;
    }

    // The seed on the running map: the admin token's /api/status carries it; the shared link's answer and the public
    // answer (which is also what a token-free /api/status gets when StatusPublic allows it) never do. The regression map
    // is token-locked, so its public answer is asked of the running server directly.
    private void CheckLiveSeed(string root, string token)
    {
        string admin = ReadStatus(root, token, out int adminCode);
        LiveResult(adminCode == 200 && _expectedSeedFragment.Length > 0 && admin.Contains(_expectedSeedFragment) &&
                   admin.Contains("\"view\":\"admin\""),
            "the running map's admin status carries this world's seed (HTTP " + adminCode + ")");

        object? server = RunningHttpServer();
        if (server == null)
        {
            LiveResult(false, "the running map server is readable for the seed checks");
            return;
        }

        string shareToken = AccessTools.Property(server.GetType(), "ShareToken").GetValue(server, null) as string ?? "";
        if (shareToken.Length == 0)
        {
            LiveResult(false, "the regression map has a share token for the shared-view seed check");
        }
        else
        {
            string shared = ReadStatus(root, shareToken, out int sharedCode);
            LiveResult(sharedCode == 200 && shared.Contains("\"view\":\"shared\"") && !HasSeed(shared),
                "the shared link's status has no seed (HTTP " + sharedCode + ")");
        }

        string publicStatus = BuildRunningStatus(server, "Public");
        LiveResult(publicStatus.Contains("\"view\":\"public\"") && !HasSeed(publicStatus),
            "the public status, also the token-free one, has no seed");
        string sharedStatus = BuildRunningStatus(server, "Shared");
        LiveResult(sharedStatus.Contains("\"view\":\"shared\"") && !HasSeed(sharedStatus),
            "the running server builds no seed into a shared status");
    }

    private static bool HasSeed(string json) =>
        json.IndexOf("\"seed\":", StringComparison.Ordinal) >= 0 ||
        json.IndexOf("\"seedName\":", StringComparison.Ordinal) >= 0;

    // Plain reference reads only: this runs off the main thread, like the map's own request threads.
    private static object? RunningHttpServer()
    {
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        object? behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null);
        return behaviour is null ? null : AccessTools.Field(behaviourType, "_httpServer").GetValue(behaviour);
    }

    private static string BuildRunningStatus(object server, string view)
    {
        Type type = server.GetType();
        object level = Enum.Parse(AccessTools.Inner(type, "ViewLevel"), view);
        var getSnapshot = (Func<LiveMapSnapshot>)AccessTools.Field(type, "_getSnapshot").GetValue(server);
        object?[] args = { getSnapshot(), level, null };
        return (string)AccessTools.Method(type, "BuildStatusJson").Invoke(server, args);
    }

    private static string ReadStatus(string root, string token, out int code)
    {
        var request = (HttpWebRequest)WebRequest.Create(root + "/api/status");
        request.Headers["X-LiveMap-Token"] = token;
        request.Timeout = 5000;
        request.KeepAlive = false;
        try
        {
            using var response = (HttpWebResponse)request.GetResponse();
            code = (int)response.StatusCode;
            using var reader = new StreamReader(response.GetResponseStream());
            return reader.ReadToEnd();
        }
        catch (WebException exception) when (exception.Response is HttpWebResponse refused)
        {
            code = (int)refused.StatusCode;
            refused.Close();
            return "";
        }
    }

    private static bool StatusAnswers(string root, string token)
    {
        try
        {
            var request = (HttpWebRequest)WebRequest.Create(root + "/api/status");
            request.Headers["X-LiveMap-Token"] = token;
            request.Timeout = 2000;
            request.KeepAlive = false;
            using (request.GetResponse()) { }
            return true;
        }
        catch (WebException)
        {
            return false;
        }
    }

    private static int OpenEventStream(string root, string token, out string firstLine)
    {
        firstLine = "";
        var request = (HttpWebRequest)WebRequest.Create(root + "/api/events");
        request.Headers["X-LiveMap-Token"] = token;
        request.Timeout = 10000;
        request.ReadWriteTimeout = 10000;
        request.KeepAlive = false;
        try
        {
            var response = (HttpWebResponse)request.GetResponse();
            int code = (int)response.StatusCode;
            var reader = new StreamReader(response.GetResponseStream());
            firstLine = reader.ReadLine() ?? "";
            request.Abort();
            return code;
        }
        catch (WebException exception) when (exception.Response is HttpWebResponse refused)
        {
            int code = (int)refused.StatusCode;
            refused.Close();
            return code;
        }
    }

    private static void ObserverPrefix() { }

    private static void ObserverPostfix() { }

    private static bool SkippingPrefix() => true;

    private static void ForeignQueuePostfix(ref int __result) { }

    private static void ForeignRatePostfix() { }

    private static int PlayFabGate(int bytesInFlight)
    {
        var socket = (ZPlayFabSocket)FormatterServices.GetUninitializedObject(typeof(ZPlayFabSocket));
        var queue = new ZPlayFabSocket.InFlightQueue();
        queue.Enqueue(new byte[bytesInFlight]);
        Set(socket, "m_inFlightQueue", queue);
        return NetworkModule.QueueForSendGate(socket);
    }

    // One call of the real ZDOMan.SendZDOs for a fresh player standing at center whose socket
    // reports `queue` bytes already on the way; returns the size of the package it sent.
    private int SendOnce(Vector3 center, int queue, out bool sent)
    {
        var socket = new RecordingSocket { Queue = queue };
        var netPeer = new ZNetPeer(socket, server: false)
        {
            m_uid = 424242,
            m_refPos = center,
            m_simulationDistance = SimulationDistance.OriginalDistance,
        };
        object peer = Activator.CreateInstance(AccessTools.Inner(typeof(ZDOMan), "ZDOPeer"), nonPublic: true);
        Set(peer, "m_peer", netPeer);
        sent = (bool)AccessTools.Method(typeof(ZDOMan), "SendZDOs").Invoke(ZDOMan.instance, new[] { peer, (object)false });
        Check(sent == (socket.Sent.Count == 1), "SendZDOs reports exactly what it put on the socket");
        return socket.Sent.Count == 0 ? 0 : socket.Sent[0];
    }

    private static int SteamRate(ESteamNetworkingConfigValue key)
    {
        ulong size = 4;
        var type = ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32;
        GCHandle handle = GCHandle.Alloc(new byte[4], GCHandleType.Pinned);
        try
        {
            ESteamNetworkingGetConfigValueResult result = SteamGameServerNetworkingUtils.GetConfigValue(
                key, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero, out type, handle.AddrOfPinnedObject(), ref size);
            return result == ESteamNetworkingGetConfigValueResult.k_ESteamNetworkingGetConfigValue_OK ||
                   result == ESteamNetworkingGetConfigValueResult.k_ESteamNetworkingGetConfigValue_OKInherited
                ? Marshal.ReadInt32(handle.AddrOfPinnedObject())
                : -1;
        }
        finally
        {
            handle.Free();
        }
    }

    private sealed class RecordingSocket : ISocket
    {
        public int Queue;
        public readonly List<int> Sent = new();
        public bool IsConnected() => true;
        public void Send(ZPackage pkg) => Sent.Add(pkg.Size());
        public ZPackage Recv() => null!;
        public int GetSendQueueSize() => Queue;
        public int GetCurrentSendRate() => 0;
        public bool IsHost() => false;
        public void Dispose() { }
        public bool GotNewData() => false;
        public void Close() { }
        public string GetEndPointString() => "recording";
        public void GetAndResetStats(out int totalSent, out int totalRecv) { totalSent = 0; totalRecv = 0; }
        public void GetConnectionQuality(out float localQuality, out float remoteQuality, out int ping, out float outByteSec, out float inByteSec)
        { localQuality = remoteQuality = 1f; ping = 0; outByteSec = inByteSec = 0f; }
        public ISocket Accept() => null!;
        public int GetHostPort() => 0;
        public bool Flush() => true;
        public string GetHostName() => "recording";
        public void VersionMatch() { }
    }

    private static object? Call(object target, string name, params object[] args) =>
        AccessTools.Method(target as Type ?? target.GetType(), name).Invoke(target is Type ? null : target, args);
}

// Issue #10 stand-in: another server plugin that rewrites the same vanilla player-limit check in ZNet.RPC_PeerInfo
// (`GetNrOfPlayers() >= 10` becomes `>= 64`). Without a dependency and with a GUID that sorts first it patches before
// ValheimOne, as in the report. Does nothing unless VALHEIMONE_CAP_CONFLICT=1.
[BepInPlugin("com.humangenome.aaa.capconflict", "ValheimOne cap conflict stand-in", "1.0.0")]
public sealed class CapConflictStandIn : BaseUnityPlugin
{
    internal const int StandInLimit = 64;
    internal static bool Patched;

    private void Awake()
    {
        if (Environment.GetEnvironmentVariable("VALHEIMONE_CAP_CONFLICT") != "1") return;
        new Harmony("com.humangenome.aaa.capconflict").Patch(
            AccessTools.Method(typeof(ZNet), "RPC_PeerInfo"),
            transpiler: new HarmonyMethod(typeof(CapConflictStandIn), nameof(Transpiler)));
        Patched = true;
        Logger.LogInfo("cap conflict stand-in: patched ZNet.RPC_PeerInfo before ValheimOne");
    }

    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo getNr = AccessTools.Method(typeof(ZNet), nameof(ZNet.GetNrOfPlayers));
        CodeInstruction? previous = null;
        foreach (CodeInstruction code in instructions)
        {
            if (previous != null && previous.Calls(getNr) && code.LoadsConstant(10))
            {
                code.opcode = OpCodes.Ldc_I4;
                code.operand = StandInLimit;
            }

            previous = code;
            yield return code;
        }
    }

    internal static int CountAnchoredLimit(List<CodeInstruction> codes)
    {
        MethodInfo getNr = AccessTools.Method(typeof(ZNet), nameof(ZNet.GetNrOfPlayers));
        int found = 0;
        for (int i = 1; i < codes.Count; i++)
        {
            if (codes[i - 1].Calls(getNr) && codes[i].LoadsConstant(10)) found++;
        }

        return found;
    }
}

// Opt-in spatial fixture for browser checks. It records known coordinates using
// the real fog tracker and must only run in a disposable test world.
[BepInPlugin("com.humangenome.valheimone.foggeometry", "ValheimOne fog geometry probe", "1.0.0")]
[BepInDependency(ValheimOnePlugin.PluginGuid)]
public sealed class FogGeometryProbe : BaseUnityPlugin
{
    private bool _done;
    private float _next;

    private void Awake()
    {
        enabled = Environment.GetEnvironmentVariable("VALHEIMONE_FOG_GEOMETRY") == "1";
    }

    private void Update()
    {
        if (_done || Time.realtimeSinceStartup < _next) return;
        _next = Time.realtimeSinceStartup + 0.5f;
        Type behaviourType = typeof(ValheimOnePlugin).Assembly.GetType("ValheimOne.LiveMap.LiveMapBehaviour", true)!;
        var behaviour = AccessTools.Property(behaviourType, "Instance").GetValue(null, null) as UnityEngine.Object;
        if (behaviour == null) return;
        object? server = AccessTools.Field(behaviourType, "_httpServer").GetValue(behaviour);
        if (server == null || !(bool)AccessTools.Property(server.GetType(), "IsRunning").GetValue(server, null)) return;
        object? tracker = AccessTools.Field(behaviourType, "_fogTracker").GetValue(behaviour);
        if (tracker == null) return;
        Type type = tracker.GetType();
        AccessTools.Method(type, "Stamp").Invoke(tracker, new object[] { 3000f, -3000f });
        AccessTools.Method(type, "Stamp").Invoke(tracker, new object[] { -6120f, 4632f });
        AccessTools.Method(type, "MarkChanged").Invoke(tracker, Array.Empty<object>());
        AccessTools.Method(type, "PublishPending").Invoke(tracker, new object[] { true });
        string directory = Path.Combine(Paths.ConfigPath, "runtime-regression");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "fog-geometry-ready.json"),
            "{\"worldSpan\":24576,\"points\":[{\"x\":3000,\"z\":-3000},{\"x\":-6120,\"z\":4632}]}");
        Logger.LogInfo("FOG GEOMETRY READY: known world coordinates recorded in the native tracker.");
        _done = true;
    }
}
