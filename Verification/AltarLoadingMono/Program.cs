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
    private static int Checks, Builds, Writes, ValidityQueries;
    private static HashSet<AssetID>? LastExclusions;
    private static bool LastReuse;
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
        CheckEmptyLocationStamp();
        World = (ZoneSystem)FormatterServices.GetUninitializedObject(typeof(ZoneSystem));
        World.m_locations = new List<ZoneSystem.ZoneLocation> { new ZoneSystem.ZoneLocation() };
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
        try
        {
            CheckAutomaticPolicy(plugin, manifestPath, scratch, manifest!.m_assetToLocationMap.Keys.ToList());
            CheckRuntimeTraversal(plugin);
            System.Console.WriteLine($"PASS: {Checks} altar loading checks; {manifest.AssetCount} MWL asset IDs. Original parser and compiled plugin decisions; native scene/scan/write boundaries substituted. No Unity world or performance measurement.");
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private sealed class NameOnlyLoader : RealProxy
    {
        internal readonly AssetID RoomId = new AssetID(7, 0, 0, 1);
        internal NameOnlyLoader() : base(typeof(IAssetLoader)) { }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            bool known = RoomId.Equals(call.GetArg(0));
            object result = call.MethodName switch
            {
                nameof(IAssetLoader.IsAvailable) => known,
                nameof(IAssetLoader.GetName) when known => " dvergr_new_bossroom_ENTRANCE02 ",
                _ => throw new InvalidOperationException("Unexpected asset access during name lookup: " + call.MethodName)
            };
            return new ReturnMessage(result, null, 0, call.LogicalCallContext, call);
        }
    }

    private static void CheckPrefabNames(Assembly plugin)
    {
        var loader = new NameOnlyLoader();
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

    private static void CheckEmptyLocationStamp()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        Type type = Generator.GetNestedType("EmptyLocations", BindingFlags.NonPublic)!;
        object New(string inputs) => Activator.CreateInstance(type, flags, null, new object[] { inputs }, null)!;
        const string ids = "one\ntwo";
        string stamp = (string)type.GetMethod("Stamp", flags)!.Invoke(New("plugins"), new object[] { "reference", ids })!;
        string stored = stamp + "\n" + ids;
        HashSet<string> Read(string text, string inputs = "plugins", string reference = "reference")
        {
            object index = New(inputs);
            type.GetMethod("Read", flags)!.Invoke(index, new object[] { text, reference });
            return (HashSet<string>)type.GetField("Previous", flags)!.GetValue(index)!;
        }
        Check(Read(stored).SetEquals(new[] { "one", "two" }), "matching empty locations are reusable");
        Check(Read(stored, "changed").Count == 0, "changed inputs invalidate the index");
        Check(Read(stored, reference: "edited").Count == 0, "edited output invalidates the index");
        Check(Read(stored + "\nextra").Count == 0, "modified index is ignored");
        Check(Read(stamp).Count == 0, "truncated index is ignored");
    }

    private static void CheckAutomaticPolicy(Assembly plugin, string manifestPath, string scratch, List<AssetID> ids)
    {
        string header = (string)Generator.GetField("PartialReferenceHeader", Static)!.GetRawConstantValue()!;
        Type files = plugin.GetType("BossRules.AltarConfigurationFiles", true)!;
        string placeholder = (string)files.GetMethod("BuildReferencePlaceholderYaml", Static)!.Invoke(null, null)!;
        bool MayWrite() => (bool)Generator.GetMethod("CanWritePartialReference", Static)!.Invoke(null, new object[] { ReferencePath })!;
        Check(MayWrite(), "new reference permits partial generation");
        File.WriteAllText(ReferencePath, placeholder);
        Check(MayWrite(), "startup placeholder permits partial generation");
        File.WriteAllText(ReferencePath, header + "\n[]\n");
        Check(MayWrite(), "marked partial reference permits refresh");
        const string full = "# full export\n- prefab: MWL_Test\n  itemStands: []\n";
        File.WriteAllText(ReferencePath, full);
        Check(!MayWrite(), "existing full reference cannot become partial");

        Reset(); Auto();
        Check(Builds == 1 && LastExclusions == null && Writes == 1, "without MWL, normal full auto scan remains available");
        Check(LastReuse, "automatic scan consults the empty-location index");
        Auto(); Check(Builds == 1, "completed auto scan does not repeat per Update");
        InstallMwl(Path.Combine(Path.GetDirectoryName(manifestPath)!, "More_World_Locations_AIO.dll"));
        Reset(); Auto();
        Check(Builds == 0 && Writes == 0 && File.ReadAllText(ReferencePath) == full, "MWL preserves full reference before scanning");

        File.WriteAllText(ReferencePath, placeholder);
        Reset(); Auto();
        Check(Builds == 1 && Writes == 1 && LastExclusions != null && ids.All(LastExclusions.Contains), "automatic scan receives every installed MWL exclusion");
        Check(LastReuse, "partial automatic scan retains cache eligibility after exclusions");
        Check(LastExclusions!.Count == ids.Count, "exclusions contain only manifest IDs");
        int builds = Builds;
        Auto(); Check(Builds == builds, "restricted auto scan completes once");
        Copy(Generator.GetMethod("ExportFullReference", Static)!).Invoke(null, null);
        Check(Builds == builds + 1 && LastExclusions == null, "explicit full export bypasses automatic MWL exclusions");
        Check(!LastReuse, "manual export bypasses the automatic index");

        MethodInfo capture = Copy(Generator.GetMethod("TryCaptureReferenceEntries", Static)!);
        var excluded = new HashSet<AssetID>(ids);
        var loaded = new List<ZoneSystem.ZoneLocation>();
        foreach (AssetID id in ids)
        {
            var location = new ZoneSystem.ZoneLocation { m_prefab = new SoftReference<UnityEngine.GameObject>(id) };
            object?[] captureArgs = { location, excluded, new HashSet<string>(), loaded, null, null };
            Check(!(bool)capture.Invoke(null, captureArgs)!, "excluded location is rejected");
        }
        Check(ValidityQueries == 0 && loaded.Count == 0, "all MWL exclusions precede even loader validity access");
        AssetID unrelated = new AssetID(0xB055, 0, 0, 1);
        Check(!excluded.Contains(unrelated), "unrelated fixture ID is outside installed manifest");
        object?[] ordinary = { new ZoneSystem.ZoneLocation { m_prefab = new SoftReference<UnityEngine.GameObject>(unrelated) }, excluded, new HashSet<string>(), loaded, null, null };
        capture.Invoke(null, ordinary);
        Check(ValidityQueries == 1, "non-MWL locations reach the normal loader validation");

        InstallMwl(Path.Combine(scratch, "Missing.dll"));
        Reset(); Auto(); Auto();
        Check(Builds == 0 && Writes == 0 && Done(), "missing manifest defers this world without full fallback or repeated scans");
        File.WriteAllText(Path.Combine(scratch, "assetBundleManifest_full"), "invalid manifest");
        Reset(); Auto();
        Check(Builds == 0 && Writes == 0 && Done(), "malformed manifest preserves references and defers scanning");

        InstallMwl(Path.Combine(Path.GetDirectoryName(manifestPath)!, "More_World_Locations_AIO.dll"));
        Reset(); Server = false; Auto();
        Copy(Generator.GetMethod("ExportFullReference", Static)!).Invoke(null, null);
        Check(Builds == 0 && Writes == 0 && !Done(), "remote clients cannot auto scan or explicitly export");
        Server = true; Authority = false; Auto();
        Copy(Generator.GetMethod("ExportFullReference", Static)!).Invoke(null, null);
        Check(Builds == 0 && Writes == 0, "server role without sync authority cannot scan");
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
        Builds = Writes = 0; LastExclusions = null; Server = Authority = true;
    }
    private static bool Done() => (bool)Generator.GetField("_autoRefreshDone", Static)!.GetValue(null)!;
    private static void Auto() => Copy(Generator.GetMethod("TryAutoRefreshReferenceConfigurationFile", Static)!).Invoke(null, null);
    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL: " + name);
        Checks++;
    }

    // Run production control flow, replacing only native scene/clock and scan/write boundaries.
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
                "IsQueenDungeonReferenceDataReady" => nameof(Ready),
                "BuildReferenceConfigurationContent" => nameof(RecordScan),
                "WriteReferenceConfigurationFile" => nameof(RecordWrite), _ => null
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
                : type.StartsWith("SoftReferenceableAssets.SoftReference`1") && target.Name == "get_IsValid" ? nameof(RecordValidity)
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
    private static bool RecordValidity(ref SoftReference<UnityEngine.GameObject> prefab) { ValidityQueries++; return false; }
    private static string RecordScan(out int count, HashSet<AssetID>? exclusions, bool reuse)
    {
        LastReuse = reuse;
        count = 1; Builds++; LastExclusions = exclusions; return "fixture content";
    }
    private static void RecordWrite(string content) => Writes++;
    private static bool IsAltarEnabled() => AltarEnabled;
    private static OfferingBowl[] ScanBowls(UnityEngine.Component root, bool inactive) { BowlScans++; return Array.Empty<OfferingBowl>(); }
    private static ItemStand[] ScanStands(UnityEngine.Component root, bool inactive) { StandScans++; return Array.Empty<ItemStand>(); }
    private static void RecordRestore(IEnumerable<OfferingBowl> bowls, IEnumerable<ItemStand> stands) => Restores++;
    private static void RecordMark(IEnumerable<OfferingBowl> bowls, UnityEngine.Transform root, string prefab) { }
    private static object StopState(object component) => throw new InvalidOperationException("fixture component state");
}
