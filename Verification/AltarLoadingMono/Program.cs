using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Runtime.Serialization;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using Mono.Cecil;
using MonoMod.Utils;
using SoftReferenceableAssets;

internal static class Program
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string MwlGuid = "warpalicious.More_World_Locations_AIO";
    private static Type Generator = null!;
    private static ZoneSystem World = null!;
    private static string ReferencePath = "";
    private static bool Server = true, Authority = true;
    private static int Checks, Builds;
    private static int ScanCount = 1;
    private static int FailedLoads, Releases;
    private static bool UseRealScan;
    private static bool LastPartial;
    private static readonly HashSet<AssetID> Queried = new();
    private static readonly List<AssetID> Scanned = new();
    private static Type AltarRuntime = null!;
    private static bool AltarEnabled = true;
    private static int BowlScans, StandScans, Restores;

    private static int Main(string[] args)
    {
        string[] dirs = { Path.GetDirectoryName(Path.GetFullPath(args[0]))!, args[1], args[2] };
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string? path = dirs.Select(d => Path.Combine(d, new AssemblyName(e.Name).Name + ".dll")).FirstOrDefault(File.Exists);
            return path == null ? null : Assembly.LoadFrom(path);
        };
        try { Run(Assembly.LoadFrom(args[0])); return 0; }
        catch (Exception ex) { System.Console.Error.WriteLine(ex); return 1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(Assembly plugin)
    {
        // Expected malformed-manifest diagnostics must not call Unity's native logger.
        UnityEngine.Debug.unityLogger.logEnabled = false;
        CheckPrefabNames(plugin);
        Generator = plugin.GetType("BossRules.AltarReferenceGenerator", true)!;
        World = (ZoneSystem)FormatterServices.GetUninitializedObject(typeof(ZoneSystem));
        World.m_locations = new List<ZoneSystem.ZoneLocation> { Location("A", new AssetID(0xB055, 0, 0, 1)) };
        string manifestPath = Environment.GetEnvironmentVariable("BOSSRULES_TEST_MWL_MANIFEST")
            ?? throw new InvalidOperationException("Set BOSSRULES_TEST_MWL_MANIFEST to the installed assetBundleManifest_full.");
        var manifest = SoftReferenceableAssets.AssetBundleManifest.DeserializeFromDisk(manifestPath);
        Check(manifest != null && manifest.AssetCount > 0, "original game parser reads installed MWL manifest");
        string tempRoot = Path.GetFullPath(Path.GetTempPath());
        string scratch = Path.GetFullPath(Path.Combine(tempRoot, "BossRules-AltarLoading-" + Guid.NewGuid().ToString("N")));
        if (!scratch.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid scratch path");
        Directory.CreateDirectory(scratch);
        ReferencePath = Path.Combine(scratch, "reference.yml");
        typeof(Paths).GetMethod("SetExecutablePath", Static)!.Invoke(null,
            new object[] { Path.Combine(scratch, "fixture.exe"), scratch, Path.GetDirectoryName(typeof(ZoneSystem).Assembly.Location)!, Array.Empty<string>() });
        FieldInfo loader = typeof(Runtime).GetField("s_assetLoader", Static)!;
        object? previous = loader.GetValue(null);
        loader.SetValue(null, new TestLoader(scan: true).GetTransparentProxy());
        try
        {
            CheckAutomaticPolicy(plugin, manifestPath, scratch, manifest!.m_assetToLocationMap.Keys.ToList());
            CheckRuntimeTraversal(plugin);
            System.Console.WriteLine($"PASS: {Checks} altar loading checks; {manifest.AssetCount} MWL asset IDs. Original parser, cache and file writes; native scene and scan boundaries substituted.");
        }
        finally
        {
            loader.SetValue(null, previous);
            Directory.Delete(scratch, recursive: true);
        }
    }

    private sealed class TestLoader : RealProxy
    {
        internal readonly AssetID RoomId = new AssetID(7, 0, 0, 1);
        private readonly bool _scan;
        internal TestLoader(bool scan = false) : base(typeof(IAssetLoader)) => _scan = scan;

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            AssetID id = (AssetID)call.GetArg(0);
            if (_scan) Queried.Add(id);
            if (UseRealScan && call.MethodName == nameof(IAssetLoader.Load))
            {
                FailedLoads++;
                return new ReturnMessage(LoadResult.Failed, null, 0, call.LogicalCallContext, call);
            }
            if (UseRealScan && call.MethodName == nameof(IAssetLoader.Release))
            {
                Releases++;
                return new ReturnMessage(null, null, 0, call.LogicalCallContext, call);
            }
            bool known = RoomId.Equals(id);
            object result = call.MethodName switch
            {
                nameof(IAssetLoader.IsAvailable) => _scan || known,
                nameof(IAssetLoader.GetName) when known => " dvergr_new_bossroom_ENTRANCE02 ",
                _ => throw new InvalidOperationException("Unexpected asset access during name lookup: " + call.MethodName)
            };
            return new ReturnMessage(result, null, 0, call.LogicalCallContext, call);
        }
    }

    private static void CheckPrefabNames(Assembly plugin)
    {
        var loader = new TestLoader();
        FieldInfo field = typeof(Runtime).GetField("s_assetLoader", Static)!;
        object? previous = field.GetValue(null);
        field.SetValue(null, loader.GetTransparentProxy());
        try
        {
            MethodInfo resolve = plugin.GetType("BossRules.AltarLocationResolver", true)!.GetMethod("GetZoneLocationPrefabName", Static)!;
            MethodInfo match = plugin.GetType("BossRules.QueenDungeonAltarSupport", true)!.GetMethod("IsTargetRoom", Static)!;
            string Name(ZoneSystem.ZoneLocation location) => (string)resolve.Invoke(null, new object[] { location })!;
            var prefab = new SoftReference<UnityEngine.GameObject>(loader.RoomId);
            var location = new ZoneSystem.ZoneLocation { m_prefab = prefab, m_prefabName = " DN_Bossroom:custom " };
            Check(Name(location) == "DN_Bossroom:custom", "configured location name takes precedence over the asset name");
            location.m_prefabName = null;
            Check(Name(location) == "dvergr_new_bossroom_ENTRANCE02", "location falls back to the registered asset name without a load");
            Check((bool)match.Invoke(null, new object[] { new DungeonDB.RoomData { m_prefab = prefab } })!, "Queen room is recognized without loading it");
            location.m_prefab = new SoftReference<UnityEngine.GameObject>(new AssetID(8, 0, 0, 1));
            Check(Name(location) == "", "unknown asset ID is skipped without a name lookup");
        }
        finally { field.SetValue(null, previous); }
    }

    private static void CheckRuntimeTraversal(Assembly plugin)
    {
        AltarRuntime = plugin.GetType("BossRules.AltarRuntime", true)!;
        FieldInfo applied = AltarRuntime.GetField("_hasAppliedAltarOverrides", Static)!;
        var entries = (IDictionary)AltarRuntime.GetField("ActiveEntriesByPrefab", Static)!.GetValue(null)!;
        var root = (UnityEngine.Transform)FormatterServices.GetUninitializedObject(typeof(UnityEngine.Transform));
        MethodInfo reconcile = Copy(AltarRuntime.GetMethod("ReconcileRootLocked", Static)!);
        void Reconcile(string name) => reconcile.Invoke(null, new object[] { root, name });
        void ResetCounts() { BowlScans = StandScans = Restores = 0; }
        entries.Clear(); applied.SetValue(null, false);
        Reconcile("MWL_Unconfigured"); Reconcile("Vanilla_Unconfigured");
        Check(BowlScans == 0 && StandScans == 0 && Restores == 0, "fresh unconfigured roots do not traverse altar components");

        Type entryType = plugin.GetType("BossRules.AltarConfigurationEntry", true)!;
        Type bowlDefinition = plugin.GetType("BossRules.AltarOfferingBowlDefinition", true)!;
        var bucket = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(entryType))!;
        object entry = Activator.CreateInstance(entryType)!;
        object definition = Activator.CreateInstance(bowlDefinition)!;
        bowlDefinition.GetProperty("BossItems")!.SetValue(definition, (int?)7);
        entryType.GetProperty("OfferingBowl")!.SetValue(entry, definition);
        bucket.Add(entry); entries.Add("MWL_Configured", bucket);
        Reconcile("MWL_Configured");
        Check(BowlScans == 1 && StandScans == 1 && Restores == 1, "new MWL override remains eligible for normal traversal");
        ResetCounts(); AltarEnabled = false; Reconcile("MWL_Configured");
        Check(BowlScans == 0 && StandScans == 0, "disabled rules with no prior edits avoid traversal");
        AltarEnabled = true;

        // Execute actual field assignment, stopping only at the Unity component-state boundary.
        var bowl = (OfferingBowl)FormatterServices.GetUninitializedObject(typeof(OfferingBowl));
        StopAtComponentState(Copy(AltarRuntime.GetMethod("ApplyOfferingBowl", Static)!), bowl, definition, "MWL_Configured");
        Check(bowl.m_bossItems == 7 && (bool)applied.GetValue(null)!, "offering mutation records restoration obligation before state access");
        entries.Clear(); ResetCounts(); Reconcile("Corrected_Unconfigured_Name");
        Check(BowlScans == 1 && StandScans == 1 && Restores == 1, "removed rule or corrected root name retains restoration traversal");
        AltarEnabled = false; Reconcile("Corrected_Unconfigured_Name");
        Check(Restores == 2, "disabling rules after edits retains restoration traversal");
        AltarEnabled = true;

        object emptyEntries = Activator.CreateInstance(typeof(List<>).MakeGenericType(entryType))!;
        AltarRuntime.GetMethod("Reload", Static)!.Invoke(null, new[] { emptyEntries });
        Check((bool)applied.GetValue(null)!, "YAML reload cannot discard prior restoration obligations");
        AltarRuntime.GetMethod("Shutdown", Static)!.Invoke(null, null);
        Check(!(bool)applied.GetValue(null)!, "shutdown clears the guard after existing cleanup");

        Type standDefinition = plugin.GetType("BossRules.AltarItemStandDefinition", true)!;
        var stand = (ItemStand)FormatterServices.GetUninitializedObject(typeof(ItemStand));
        StopAtComponentState(Copy(AltarRuntime.GetMethod("ApplyItemStand", Static)!), stand, Activator.CreateInstance(standDefinition)!, "MWL_Configured");
        Check((bool)applied.GetValue(null)!, "stand overrides also retain restoration traversal, including interrupted application");
        AltarRuntime.GetMethod("Shutdown", Static)!.Invoke(null, null);
        ResetCounts(); Reconcile("MWL_Unconfigured");
        Check(BowlScans == 0 && StandScans == 0, "fresh runtime restores the no-override fast path");
    }

    private static void StopAtComponentState(MethodInfo method, params object[] args)
    {
        try { method.Invoke(null, args); throw new InvalidOperationException("Missing state boundary"); }
        catch (TargetInvocationException ex) when (ex.GetBaseException().Message == "fixture component state") { }
    }

    private static ZoneSystem.ZoneLocation Location(string name, AssetID id) =>
        new() { m_prefabName = name, m_prefab = new SoftReference<UnityEngine.GameObject>(id) };

    private static void LoaderPostfix() { }
    private sealed class FixturePlugin : BaseUnityPlugin { }

    private static void CheckAutomaticPolicy(Assembly plugin, string manifestPath, string scratch, List<AssetID> ids)
    {
        string header = (string)Generator.GetField("PartialReferenceHeader", Static)!.GetRawConstantValue()!;
        Type files = plugin.GetType("BossRules.AltarConfigurationFiles", true)!;
        string placeholder = (string)files.GetMethod("BuildReferencePlaceholderYaml", Static)!.Invoke(null, null)!;
        bool MayWrite() => (bool)Generator.GetMethod("CanWritePartialReference", Static)!.Invoke(null, new object[] { ReferencePath })!;
        void Manual() => Copy(Generator.GetMethod("ExportFullReference", Static)!).Invoke(null, null);
        void Enter(int expected, string reason)
        {
            Reset(); Auto();
            Check(Builds == expected && Done(), reason);
        }

        Check(MayWrite(), "new reference permits partial generation");
        File.WriteAllText(ReferencePath, placeholder);
        Check(MayWrite(), "startup placeholder permits partial generation");
        File.WriteAllText(ReferencePath, header + "\n[]\n");
        Check(MayWrite(), "marked partial reference permits refresh");
        File.WriteAllText(ReferencePath, "# legacy full export\n- prefab: A\n");
        Check(!MayWrite(), "existing full reference cannot become partial");

        // Exercise the same Harmony target as Jotunn without initializing Unity or loading Jotunn.
        var harmony = new Harmony("BossRules.Tests.AltarReference");
        var loader = typeof(AssetID).Assembly.GetType("SoftReferenceableAssets.AssetBundleLoader", true)!;
        var method = loader.GetMethod("GetAllAssetPathsMappedToAssetID")!;
        harmony.Patch(method, postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(LoaderPostfix), Static)));
        Check(Harmony.GetAllPatchedMethods().Contains(method), "asset loader really is patched");
        Enter(1, "legacy output without a stamp is scanned once");
        Check(!LastPartial, "normal automatic export is full");
        Auto(); Check(Builds == 1, "completed auto scan does not repeat per Update");
        string full = File.ReadAllText(ReferencePath);
        string stamp = Path.Combine(scratch, "cache", ".altar-reference.sha256");
        string initial = File.ReadAllText(stamp);
        Enter(0, "unchanged world skips scan even with patched asset loader");
        Manual();
        Check(Builds == 1 && !LastPartial, "manual refresh ignores a matching stamp");
        Enter(0, "manual refresh permits reuse on next world");
        harmony.UnpatchSelf();

        var locations = World.m_locations;
        locations.Add(Location("B", new AssetID(0xB055, 0, 0, 2)));
        Enter(1, "new location invalidates stamp");
        Check(File.ReadAllText(stamp) != initial && File.ReadAllText(ReferencePath) == full, "stamp updates even for identical output");
        locations.Reverse();
        Enter(0, "reordering distinct locations does not force a scan");
        locations[0].m_prefabName = "Renamed";
        Enter(1, "renamed location invalidates stamp");
        locations[0] = Location("Renamed", new AssetID(0xB055, 0, 0, 3));
        Enter(1, "changed asset ID invalidates stamp");
        locations.RemoveAt(0);
        Enter(1, "removed location invalidates stamp");
        PluginInfo info = new();
        PropertyInfo instance = typeof(PluginInfo).GetProperty("Instance")!;
        instance.SetValue(info, FormatterServices.GetUninitializedObject(typeof(FixturePlugin)));
        Chainloader.PluginInfos["fixture"] = info;
        Enter(1, "added plugin invalidates stamp");
        Enter(0, "same plugin set is reusable");
        instance.SetValue(info, FormatterServices.GetUninitializedObject(plugin.GetType("BossRules.BossRulesPlugin", true)!));
        Enter(1, "same plugin GUID with a different module invalidates stamp");
        Chainloader.PluginInfos.Remove("fixture");
        Enter(1, "removed plugin invalidates stamp");
        File.WriteAllText(ReferencePath, "truncated");
        Enter(1, "edited output invalidates stamp");
        File.Delete(ReferencePath);
        Enter(1, "missing output invalidates stamp");
        File.WriteAllText(stamp, "broken");
        Enter(1, "damaged stamp triggers regeneration");

        locations[0].m_prefabName = "Changed";
        UseRealScan = true;
        Reset(); Auto(); Auto(); Manual();
        UseRealScan = false;
        Check(FailedLoads == 2 && Releases == 2, "failed loads are released and do not repeat per Update");
        Check(File.ReadAllText(stamp) == initial && File.ReadAllText(ReferencePath) == full,
            "failed prefab lookup leaves both files intact");
        ScanCount = 0;
        Reset(); Auto(); Manual();
        Check(!Done() && File.ReadAllText(stamp) == initial && File.ReadAllText(ReferencePath) == full,
            "empty automatic and manual captures preserve previous output and stamp");
        ScanCount = 1;
        Enter(1, "incomplete attempt still needs a scan");
        Enter(0, "successful retry is reusable");

        InstallMwl(Path.Combine(Path.GetDirectoryName(manifestPath)!, "More_World_Locations_AIO.dll"));
        Enter(0, "MWL preserves full reference before scanning");
        Check(File.ReadAllText(ReferencePath) == full, "MWL did not replace full output");
        File.WriteAllText(ReferencePath, placeholder);
        AssetID unrelated = locations[0].m_prefab.m_assetID;
        Check(!ids.Contains(unrelated), "unrelated fixture ID is outside MWL manifest");
        locations.AddRange(ids.Select(id => Location(id.ToString(), id)));
        Enter(1, "MWL placeholder permits generation");
        Check(LastPartial && Scanned.SequenceEqual(new[] { unrelated }), "partial export contains only ordinary location");
        foreach (AssetID id in ids)
            Check(!Queried.Contains(id), "MWL exclusion precedes even loader validity access");
        Enter(0, "partial export is reusable");
        Check(Queried.SetEquals(new[] { unrelated }), "cache lookup also avoids excluded loader access");
        Manual();
        Check(Builds == 1 && !LastPartial && ids.All(Scanned.Contains), "explicit full export includes MWL locations");
        Enter(0, "manual full export survives next MWL startup");
        File.WriteAllText(ReferencePath, placeholder);

        InstallMwl(Path.Combine(scratch, "Missing.dll"));
        Enter(0, "missing manifest defers this world without full fallback");
        File.WriteAllText(Path.Combine(scratch, "assetBundleManifest_full"), "invalid manifest");
        Enter(0, "malformed manifest defers scanning");
        Check(File.ReadAllText(ReferencePath) == placeholder, "missing or invalid manifest preserves output");

        InstallMwl(Path.Combine(Path.GetDirectoryName(manifestPath)!, "More_World_Locations_AIO.dll"));
        Reset(); Server = false; Auto(); Manual();
        Check(Builds == 0 && Queried.Count == 0 && !Done(), "remote clients cannot auto scan or explicitly export");
        Server = true; Authority = false; Auto(); Manual();
        Check(Builds == 0 && Queried.Count == 0, "server role without sync authority cannot scan");
        Authority = true;
    }

    private static void InstallMwl(string dllPath)
    {
        var info = new PluginInfo();
        typeof(PluginInfo).GetProperty("Location")!.SetValue(info, dllPath);
        Chainloader.PluginInfos[MwlGuid] = info;
    }
    private static void Reset()
    {
        Generator.GetMethod("ResetAutoRefresh", Static)!.Invoke(null, null);
        Builds = 0; Queried.Clear(); Scanned.Clear(); Server = Authority = true;
    }
    private static bool Done() => (bool)Generator.GetField("_autoRefreshDone", Static)!.GetValue(null)!;
    private static void Auto() => Copy(Generator.GetMethod("TryAutoRefreshReferenceConfigurationFile", Static)!).Invoke(null, null);
    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL: " + name);
        Checks++;
    }

    // Run production control flow with isolated paths and a substitute for the native scene scan.
    private static MethodInfo Copy(MethodInfo method)
    {
        using var body = new DynamicMethodDefinition(method);
        typeof(DynamicMethodDefinition).GetProperty(nameof(DynamicMethodDefinition.OriginalMethod))!.SetValue(body, null);
        body.OwnerType = typeof(Program);
        foreach (var instruction in body.Definition.Body.Instructions.ToArray())
        {
            if (!(instruction.Operand is MethodReference target)) continue;
            string type = target.DeclaringType.FullName;
            string? boundary = type == "BossRules.BossRulesPlugin" ? target.Name switch
            {
                "IsRuntimeServer" => nameof(IsServer), "get_IsSourceOfTruth" => nameof(IsAuthority),
                "get_AltarReferenceYamlFilePath" => nameof(GetReferencePath), _ => null
            } : type == Generator.FullName ? target.Name switch
            {
                "BuildReferenceConfigurationContent" => nameof(RecordScan), _ => null
            } : type == "BossRules.AltarRuntime" ? target.Name switch
            {
                "IsGameDataReady" => nameof(Ready), "RestoreComponents" => nameof(RecordRestore),
                "MarkOfferingBowlsReconciled" => nameof(RecordMark),
                "GetOrAddOfferingBowlRuntimeState" => nameof(StopState),
                "GetOrAddItemStandRuntimeState" => nameof(StopState), _ => null
            } : type == "ZoneSystem" && target.Name == "get_instance" ? nameof(GetWorld)
                : type == "BossRules.BossRulesConfig" && target.Name == "IsAltarRulesEnabled" ? nameof(IsAltarEnabled)
                : type == "UnityEngine.Component" && target.Name == "GetComponentsInChildren" && target is GenericInstanceMethod generic
                    ? (generic.GenericArguments[0].Name == "OfferingBowl" ? nameof(ScanBowls) : nameof(ScanStands))
                : type == "UnityEngine.Time" ? nameof(Clock)
                : type == "UnityEngine.Object" && target.Name == "op_Equality" ? nameof(SameObject)
                : type == "UnityEngine.Object" && target.Name == "op_Inequality" ? nameof(DifferentObject)
                : null;
            if (boundary == null) continue;
            instruction.OpCode = Mono.Cecil.Cil.OpCodes.Call;
            instruction.Operand = body.Module.ImportReference(typeof(Program).GetMethod(boundary, Static)!);
            if (boundary == nameof(StopState))
            {
                body.Definition.Body.GetILProcessor().InsertAfter(instruction,
                    Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Castclass, body.Module.ImportReference(target.ReturnType)));
            }
        }
        return body.Generate();
    }
    private static bool IsServer() => Server;
    private static bool IsAuthority() => Authority;
    private static bool Ready() => true;
    private static float Clock() => 10f;
    private static string GetReferencePath() => ReferencePath;
    private static ZoneSystem GetWorld() => World;
    private static bool SameObject(UnityEngine.Object? a, UnityEngine.Object? b) => ReferenceEquals(a, b);
    private static bool DifferentObject(UnityEngine.Object? a, UnityEngine.Object? b) => !ReferenceEquals(a, b);
    private static string RecordScan(out int count, List<(ZoneSystem.ZoneLocation Location, string Name)> targets, bool partial)
    {
        if (UseRealScan)
        {
            // Replace Unity's native null check, but execute the real load/release loop.
            var capture = Copy(Generator.GetMethod("CaptureReferenceEntries", Static)!);
            try { capture.Invoke(null, new object[] { targets }); }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException invalid) { throw invalid; }
            throw new InvalidOperationException("The failed asset was accepted.");
        }
        LastPartial = partial;
        Scanned.AddRange(targets.Select(target => target.Location.m_prefab.m_assetID));
        count = ScanCount;
        Builds++;
        return (partial ? Generator.GetField("PartialReferenceHeader", Static)!.GetRawConstantValue() + "\n" : "") + "- prefab: A\n";
    }
    private static bool IsAltarEnabled() => AltarEnabled;
    private static OfferingBowl[] ScanBowls(UnityEngine.Component root, bool inactive) { BowlScans++; return Array.Empty<OfferingBowl>(); }
    private static ItemStand[] ScanStands(UnityEngine.Component root, bool inactive) { StandScans++; return Array.Empty<ItemStand>(); }
    private static void RecordRestore(IEnumerable<OfferingBowl> bowls, IEnumerable<ItemStand> stands) => Restores++;
    private static void RecordMark(IEnumerable<OfferingBowl> bowls, UnityEngine.Transform root, string prefab) { }
    private static object StopState(object component) => throw new InvalidOperationException("fixture component state");
}
