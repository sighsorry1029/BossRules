using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Bootstrap;
using SoftReferenceableAssets;
using UnityEngine;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using ScanTarget = (ZoneSystem.ZoneLocation Location, string Name);

namespace BossRules;

internal sealed class AltarReferenceEntry
{
    [YamlMember(Order = 1)]
    public string Prefab { get; set; } = "";

    [YamlIgnore]
    public string PrefabAssetId { get; set; } = "";

    [YamlIgnore]
    public string SourcePrefabName { get; set; } = "";

    [YamlIgnore]
    public string OwnerName { get; set; } =
        AltarPrefabOwnerResolver.UnknownOwnerName;

    [YamlMember(Order = 2)]
    public AltarOfferingBowlDefinition? OfferingBowl { get; set; }

    [YamlMember(Order = 3)]
    public List<AltarReferenceItemStandDefinition>? ItemStands { get; set; }
}

internal sealed class AltarReferenceItemStandDefinition
{
    [YamlMember(Order = 1)]
    public string? Path { get; set; }

    [YamlMember(Order = 2)]
    public bool? CanBeRemoved { get; set; }

    [YamlMember(Order = 3)]
    public bool? AutoAttach { get; set; }

    [YamlMember(Order = 4)]
    public string? OrientationType { get; set; }

    [YamlMember(Order = 5)]
    public FlowStringListDefinition? SupportedTypes { get; set; }

    [YamlMember(Order = 6)]
    public FlowStringListDefinition? SupportedItems { get; set; }

    [YamlMember(Order = 7)]
    public FlowStringListDefinition? UnsupportedItems { get; set; }

    [YamlMember(Order = 8)]
    public float? PowerActivationDelay { get; set; }

    [YamlMember(Order = 9)]
    public string? GuardianPower { get; set; }
}

internal sealed class FlowStringListDefinition : IYamlConvertible
{
    public FlowStringListDefinition()
    {
    }

    public FlowStringListDefinition(IEnumerable<string> values)
    {
        Values = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .ToList();
    }

    public List<string> Values { get; set; } = new();

    void IYamlConvertible.Read(IParser parser, Type expectedType, ObjectDeserializer nestedObjectDeserializer)
    {
        Values.Clear();
        parser.Consume<SequenceStart>();
        while (!parser.Accept<SequenceEnd>(out _))
        {
            Values.Add((parser.Consume<Scalar>().Value ?? "").Trim());
        }

        parser.Consume<SequenceEnd>();
    }

    void IYamlConvertible.Write(IEmitter emitter, ObjectSerializer nestedObjectSerializer)
    {
        emitter.Emit(new SequenceStart(null, null, true, SequenceStyle.Flow));
        foreach (string value in Values)
        {
            emitter.Emit(new Scalar(value));
        }

        emitter.Emit(new SequenceEnd());
    }
}

internal static class AltarReferenceGenerator
{
    private const string MoreWorldLocationsGuid = "warpalicious.More_World_Locations_AIO";
    private const string PartialReferenceHeader = "# BossRules location scan: automatic-mwl-excluded-v1";
    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitDefaults)
        .Build();
    private const float AutoRefreshIdleRetryDelaySeconds = 1f;
    private const float AutoRefreshRetryDelaySeconds = 5f;
    private static bool _autoRefreshDone;
    private static AltarOfferingBowlDefinition? _queenDungeonReferenceDefinition;
    private static bool _queenDungeonReferenceCaptureAttempted;
    private static bool _queenDungeonReferenceCaptureFailed;
    private static bool _queenDungeonReferenceWarningLogged;
    private static bool _hasSeenZoneSystem;
    private static float _nextAutoRefreshAttemptAt;

    internal static void ResetAutoRefresh()
    {
        ResetAutoRefreshState();
        AltarPrefabOwnerResolver.ResetRuntimeSnapshot(allowCacheLoad: false);
    }

    internal static void ResetForZoneSystem()
    {
        ResetAutoRefreshState();
        AltarPrefabOwnerResolver.ResetRuntimeSnapshot(
            allowCacheLoad: !_hasSeenZoneSystem);
        _hasSeenZoneSystem = true;
    }

    internal static void ShutdownAutoRefresh()
    {
        ResetAutoRefreshState();
        AltarPrefabOwnerResolver.ResetRuntimeSnapshot(allowCacheLoad: false);
        _hasSeenZoneSystem = false;
    }

    private static void ResetAutoRefreshState()
    {
        _autoRefreshDone = false;
        _queenDungeonReferenceDefinition = null;
        _queenDungeonReferenceCaptureAttempted = false;
        _queenDungeonReferenceCaptureFailed = false;
        _queenDungeonReferenceWarningLogged = false;
        _nextAutoRefreshAttemptAt = 0f;
    }

    internal static void TryAutoRefreshReferenceConfigurationFile()
    {
        if (_autoRefreshDone ||
            !BossRulesPlugin.IsRuntimeServer() ||
            !BossRulesPlugin.IsSourceOfTruth)
        {
            return;
        }

        float now = Time.realtimeSinceStartup;
        if (now < _nextAutoRefreshAttemptAt)
        {
            return;
        }

        if (ZoneSystem.instance == null)
        {
            _nextAutoRefreshAttemptAt = now + AutoRefreshIdleRetryDelaySeconds;
            return;
        }

        if (ZoneSystem.instance.m_locations == null || ZoneSystem.instance.m_locations.Count == 0)
        {
            _nextAutoRefreshAttemptAt = now + AutoRefreshIdleRetryDelaySeconds;
            return;
        }

        try
        {
            if (!TryGetAutomaticScanExclusions(out HashSet<AssetID>? excludedAssets))
            {
                // An unreadable MWL manifest must not fall back to loading every location.
                _autoRefreshDone = true;
                return;
            }

            string path = BossRulesPlugin.AltarReferenceYamlFilePath;
            if (excludedAssets != null && !CanWritePartialReference(path))
            {
                BossRulesPlugin.BossRulesLogger.LogInfo(
                    "Preserved the existing full altar reference. Automatic MWL scanning is restricted; " +
                    "use bossrules:reference altar for an explicit full refresh.");
                _autoRefreshDone = true;
                return;
            }

            List<ScanTarget> targets = GetScanTargets(ZoneSystem.instance.m_locations, excludedAssets);
            if (!IsQueenDungeonReferenceDataReady(targets))
            {
                _nextAutoRefreshAttemptAt = now + AutoRefreshIdleRetryDelaySeconds;
                return;
            }

            bool partial = excludedAssets != null;
            string? inputs = GetReferenceInputs(targets, partial);
            if (IsReferenceCurrent(path, inputs))
            {
                _autoRefreshDone = true;
                BossRulesPlugin.BossRulesLogger.LogDebug("Altar reference is current. Skipped location prefab loading.");
                return;
            }

            string content = BuildReferenceConfigurationContent(out int entryCount, targets, partial);
            if (_queenDungeonReferenceCaptureFailed)
            {
                _nextAutoRefreshAttemptAt = now + AutoRefreshRetryDelaySeconds;
                return;
            }

            if (entryCount == 0)
            {
                _nextAutoRefreshAttemptAt = now + AutoRefreshIdleRetryDelaySeconds;
                return;
            }

            WriteReferenceConfigurationFile(path, content, inputs);
            _autoRefreshDone = true;
        }
        catch (InvalidDataException ex)
        {
            // A broken mod asset must not cause another expensive full scan every few seconds.
            _autoRefreshDone = true;
            BossRulesPlugin.BossRulesLogger.LogWarning(
                $"Altar reference scan incomplete. {ex.Message} Existing file preserved. Retry with bossrules:reference altar.");
        }
        catch (Exception ex)
        {
            _nextAutoRefreshAttemptAt = Time.realtimeSinceStartup + AutoRefreshRetryDelaySeconds;
            BossRulesPlugin.BossRulesLogger.LogWarning(
                $"Failed to update altar reference configuration at {BossRulesPlugin.AltarReferenceYamlFilePath}. {FormatException(ex)} Retrying in {AutoRefreshRetryDelaySeconds:0.#}s.");
        }
    }

    private static bool TryGetAutomaticScanExclusions(out HashSet<AssetID>? excludedAssets)
    {
        excludedAssets = null;
        if (!Chainloader.PluginInfos.TryGetValue(MoreWorldLocationsGuid, out var plugin))
        {
            return true;
        }

        try
        {
            string directory = Path.GetDirectoryName(plugin.Location)!;
            string? manifestPath = Directory.EnumerateFiles(directory)
                .FirstOrDefault(path => string.Equals(Path.GetFileName(path), "assetBundleManifest_full", StringComparison.OrdinalIgnoreCase));
            SoftReferenceableAssets.AssetBundleManifest? manifest = manifestPath == null
                ? null
                : SoftReferenceableAssets.AssetBundleManifest.DeserializeFromDisk(manifestPath);
            if (manifest != null && manifest.AssetCount > 0)
            {
                excludedAssets = new HashSet<AssetID>(manifest.m_assetToLocationMap.Keys);
                return true;
            }
        }
        catch (Exception ex)
        {
            BossRulesPlugin.BossRulesLogger.LogWarning($"Could not read MWL reference-scan metadata. {FormatException(ex)}");
        }

        BossRulesPlugin.BossRulesLogger.LogWarning(
            "MWL manifest unavailable: automatic altar reference generation is deferred for this world. " +
            "Existing references and altar overrides are preserved. Use bossrules:reference altar for an explicit full scan.");
        return false;
    }

    private static bool CanWritePartialReference(string path)
    {
        if (!File.Exists(path))
        {
            return true;
        }

        using StreamReader reader = File.OpenText(path);
        if (string.Equals(reader.ReadLine(), PartialReferenceHeader, StringComparison.Ordinal))
        {
            return true;
        }

        // Awake creates this empty placeholder even on a brand-new installation.
        return string.Equals(File.ReadAllText(path), AltarConfigurationFiles.BuildReferencePlaceholderYaml(), StringComparison.Ordinal);
    }

    internal static string ExportFullReference()
    {
        if (!BossRulesPlugin.IsRuntimeServer() || !BossRulesPlugin.IsSourceOfTruth)
        {
            return "Run this command on the host or dedicated server; remote clients do not scan location references.";
        }

        try
        {
            if (ZoneSystem.instance?.m_locations is not { Count: > 0 } locations)
            {
                return "Location and dungeon data are not ready. Try again after the world has loaded.";
            }

            List<ScanTarget> targets = GetScanTargets(locations, excludedAssets: null);
            if (!IsQueenDungeonReferenceDataReady(targets))
            {
                return "Location and dungeon data are not ready. Try again after the world has loaded.";
            }

            BossRulesPlugin.BossRulesLogger.LogWarning(
                "Full altar reference scan requested, including MWL interiors. This can pause the game/server and use substantial memory.");
            string? inputs = GetReferenceInputs(targets, partial: false);
            string content = BuildReferenceConfigurationContent(out int entryCount, targets, partial: false);
            if (_queenDungeonReferenceCaptureFailed || entryCount == 0)
            {
                return "Altar reference capture is incomplete; the existing file was preserved.";
            }

            WriteReferenceConfigurationFile(BossRulesPlugin.AltarReferenceYamlFilePath, content, inputs);
            _autoRefreshDone = true;
            return $"Full altar reference ready: {entryCount} entries at {BossRulesPlugin.AltarReferenceYamlFilePath}.";
        }
        catch (Exception ex)
        {
            return $"Failed to export the altar reference. {FormatException(ex)}";
        }
    }

    private static string FormatException(Exception exception)
    {
        Exception root = exception;
        while (root is TargetInvocationException && root.InnerException != null)
        {
            root = root.InnerException;
        }

        if (!ReferenceEquals(root, exception))
        {
            return $"{exception.GetType().Name}: {exception.Message} Inner {root.GetType().Name}: {root.Message}.";
        }

        return $"{exception.GetType().Name}: {exception.Message}.";
    }

    private static string BuildReferenceConfigurationContent(out int entryCount, List<ScanTarget> targets, bool partial)
    {
        _queenDungeonReferenceDefinition = null;
        _queenDungeonReferenceCaptureAttempted = false;
        _queenDungeonReferenceCaptureFailed = false;
        List<AltarReferenceEntry> entries = CaptureReferenceEntries(targets);
        entryCount = entries.Count;

        StringBuilder builder = new();
        if (partial)
        {
            builder.AppendLine(PartialReferenceHeader);
            builder.AppendLine("# MWL location interiors were not scanned automatically. Configured altar overrides still apply.");
            builder.AppendLine("# Use bossrules:reference altar on the host/server for a full scan (can be expensive).");
        }
        builder.AppendLine("# BossRules altar reference");
        builder.AppendLine("# Generated from loaded ZoneSystem location prefabs and supported nested dungeon rooms.");
        builder.AppendLine("# Copy rows to BossRules.altar.yml to override.");
        builder.AppendLine("# Refreshes when the game, plugins or locations change. Run bossrules:reference altar to force a full scan.");
        builder.Append(SerializeReferenceEntries(entries));
        return builder.ToString();
    }

    private static string SerializeReferenceEntries(IReadOnlyList<AltarReferenceEntry> entries)
    {
        if (entries.Count == 0)
        {
            return "[]" + Environment.NewLine;
        }

        StringBuilder builder = new();
        bool wroteSection = false;
        foreach (IGrouping<string, AltarReferenceEntry> section in entries
                     .OrderBy(entry =>
                         AltarPrefabOwnerResolver.GetOwnerSortBucket(
                             AltarPrefabOwnerResolver.NormalizeOwnerName(entry.OwnerName)))
                     .ThenBy(
                         entry => AltarPrefabOwnerResolver.NormalizeOwnerName(entry.OwnerName),
                         StringComparer.OrdinalIgnoreCase)
                     .ThenBy(entry => entry.Prefab, StringComparer.OrdinalIgnoreCase)
                     .GroupBy(
                         entry => AltarPrefabOwnerResolver.NormalizeOwnerName(entry.OwnerName),
                         StringComparer.OrdinalIgnoreCase))
        {
            if (wroteSection)
            {
                builder.AppendLine();
            }

            builder.Append("# ===== ")
                .Append(section.Key)
                .AppendLine(" =====");
            foreach (AltarReferenceEntry entry in section)
            {
                builder.AppendLine(SerializeReferenceEntry(entry));
            }

            wroteSection = true;
        }

        return builder.ToString();
    }

    private static string SerializeReferenceEntry(AltarReferenceEntry entry)
    {
        string serialized = Serializer.Serialize(new[] { entry }).TrimEnd('\r', '\n');
        if (!RequiresQuotedPrefabScalar(entry.Prefab))
        {
            return serialized;
        }

        int lineEnd = serialized.IndexOfAny(new[] { '\r', '\n' });
        string remaining = lineEnd >= 0 ? serialized.Substring(lineEnd) : "";
        string quotedPrefab = EscapeDoubleQuotedYamlScalar(entry.Prefab);
        return $"- prefab: \"{quotedPrefab}\"{remaining}";
    }

    private static bool RequiresQuotedPrefabScalar(string prefab)
    {
        return (prefab ?? "").IndexOf(':') >= 0;
    }

    private static string EscapeDoubleQuotedYamlScalar(string value)
    {
        return (value ?? "")
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"");
    }

    private static List<ScanTarget> GetScanTargets(List<ZoneSystem.ZoneLocation> locations, HashSet<AssetID>? excludedAssets)
    {
        List<ScanTarget> targets = new();
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (ZoneSystem.ZoneLocation location in locations)
        {
            // MWL exclusions must precede even the loader's validity and name queries.
            if (location == null || excludedAssets?.Contains(location.m_prefab.m_assetID) == true || !location.m_prefab.IsValid)
                continue;

            string name = AltarLocationResolver.GetZoneLocationPrefabName(location);
            if (name.Length > 0 && names.Add(name))
                targets.Add((location, name));
        }
        return targets;
    }

    private static List<AltarReferenceEntry> CaptureReferenceEntries(List<ScanTarget> targets)
    {
        List<AltarReferenceEntry> entries = new();
        List<ZoneSystem.ZoneLocation> loadedLocationPrefabs = new();
        try
        {
            foreach (var (location, name) in targets)
            {
                LoadResult result = location.m_prefab.Load();
                loadedLocationPrefabs.Add(location);
                GameObject? root = result == LoadResult.Succeeded ? location.m_prefab.Asset : null;
                if (root == null)
                    throw new InvalidDataException($"Could not load location '{name}'.");

                if (TryCaptureLoadedReferenceEntries(location, name, root, out IReadOnlyList<AltarReferenceEntry> locationEntries))
                {
                    entries.AddRange(locationEntries);
                }
            }

            AltarPrefabOwnerSnapshot ownerSnapshot =
                AltarPrefabOwnerResolver.GetSnapshot(entries.Select(entry =>
                    new AltarPrefabOwnerSource(
                        entry.Prefab,
                        entry.PrefabAssetId,
                        entry.SourcePrefabName)));
            foreach (AltarReferenceEntry entry in entries)
            {
                entry.OwnerName = ownerSnapshot.GetOwnerName(entry.Prefab);
            }

            return entries;
        }
        finally
        {
            Exception? firstReleaseFailure = null;
            for (int index = loadedLocationPrefabs.Count - 1; index >= 0; index--)
            {
                try
                {
                    loadedLocationPrefabs[index].m_prefab.Release();
                }
                catch (Exception ex)
                {
                    firstReleaseFailure ??= ex;
                }
            }

            if (firstReleaseFailure != null)
            {
                BossRulesPlugin.BossRulesLogger.LogWarning(
                    $"Failed to release one or more altar reference location prefabs. " +
                    $"{FormatException(firstReleaseFailure)}");
            }
        }
    }

    private static bool TryCaptureLoadedReferenceEntries(
        ZoneSystem.ZoneLocation location,
        string prefabName,
        GameObject rootPrefab,
        out IReadOnlyList<AltarReferenceEntry> entries)
    {
        entries = Array.Empty<AltarReferenceEntry>();
        List<OfferingBowl> offeringBowls = rootPrefab
            .GetComponentsInChildren<OfferingBowl>(true)
            .Where(offeringBowl => offeringBowl != null)
            .ToList();
        ItemStand[] itemStands = rootPrefab.GetComponentsInChildren<ItemStand>(true);

        List<AltarOfferingBowlDefinition> offeringBowlDefinitions = offeringBowls
            .Select(offeringBowl => ConvertReferenceOfferingBowl(
                AltarRuntime.CaptureOfferingBowlSnapshot(offeringBowl),
                offeringBowls.Count > 1
                    ? AltarRuntime.GetRelativePath(rootPrefab.transform, offeringBowl.transform)
                    : null))
            .ToList();
        if (offeringBowlDefinitions.Count == 0 &&
            QueenDungeonAltarSupport.IsSupportedLocationPrefab(prefabName))
        {
            AltarOfferingBowlDefinition? queenDungeonOfferingBowl = TryCaptureQueenDungeonOfferingBowl();
            if (queenDungeonOfferingBowl != null)
            {
                offeringBowlDefinitions.Add(queenDungeonOfferingBowl);
            }
        }

        if (offeringBowlDefinitions.Count == 0 && itemStands.Length == 0)
        {
            return false;
        }

        List<AltarReferenceItemStandDefinition>? itemStandDefinitions = itemStands.Length > 0
            ? itemStands
                .Where(itemStand => itemStand != null)
                .Select(itemStand => ConvertReferenceItemStand(rootPrefab.transform, itemStand))
                .OrderBy(itemStand => itemStand.Path, StringComparer.Ordinal)
                .ToList()
            : null;
        List<AltarReferenceEntry> capturedEntries = new();
        int entryCount = Math.Max(1, offeringBowlDefinitions.Count);
        for (int index = 0; index < entryCount; index++)
        {
            capturedEntries.Add(new AltarReferenceEntry
            {
                Prefab = prefabName,
                PrefabAssetId = location.m_prefab.m_assetID.IsValid
                    ? location.m_prefab.m_assetID.ToString()
                    : "",
                SourcePrefabName = rootPrefab.name ?? "",
                OfferingBowl = index < offeringBowlDefinitions.Count
                    ? offeringBowlDefinitions[index]
                    : null,
                ItemStands = index == 0 ? itemStandDefinitions : null
            });
        }

        entries = capturedEntries;
        return true;
    }

    private static bool IsQueenDungeonReferenceDataReady(List<ScanTarget> targets)
    {
        bool targetLocationLoaded = targets.Any(target => QueenDungeonAltarSupport.IsSupportedLocationPrefab(target.Name));
        if (!targetLocationLoaded)
        {
            return true;
        }

        if (DungeonDB.instance == null || DungeonDB.GetRooms().Count == 0)
        {
            return false;
        }

        bool targetRoomRegistered = DungeonDB.GetRooms()
            .Any(QueenDungeonAltarSupport.IsTargetRoom);
        if (!targetRoomRegistered)
        {
            WarnQueenDungeonReference(
                $"Dungeon room '{QueenDungeonAltarSupport.RoomPrefabName}' was not registered. " +
                $"Waiting to capture the '{QueenDungeonAltarSupport.LocationPrefabName}' altar reference.");
        }

        return targetRoomRegistered;
    }

    private static AltarOfferingBowlDefinition? TryCaptureQueenDungeonOfferingBowl()
    {
        if (_queenDungeonReferenceCaptureAttempted)
        {
            return _queenDungeonReferenceDefinition;
        }

        _queenDungeonReferenceCaptureAttempted = true;
        DungeonDB.RoomData? roomData = DungeonDB.GetRooms()
            .FirstOrDefault(QueenDungeonAltarSupport.IsTargetRoom);
        if (roomData == null)
        {
            MarkQueenDungeonReferenceCaptureFailed(
                $"Dungeon room '{QueenDungeonAltarSupport.RoomPrefabName}' was not registered. " +
                $"The '{QueenDungeonAltarSupport.LocationPrefabName}' altar reference could not be captured.");
            return null;
        }

        try
        {
            LoadResult result = roomData.m_prefab.Load();
            GameObject? roomPrefab = result == LoadResult.Succeeded ? roomData.m_prefab.Asset : null;
            if (roomPrefab == null)
            {
                MarkQueenDungeonReferenceCaptureFailed(
                    $"Dungeon room '{QueenDungeonAltarSupport.RoomPrefabName}' could not be loaded. " +
                    $"The '{QueenDungeonAltarSupport.LocationPrefabName}' altar reference could not be captured.");
                return null;
            }

            OfferingBowl[] offeringBowls = roomPrefab
                .GetComponentsInChildren<OfferingBowl>(true)
                .Where(QueenDungeonAltarSupport.IsTargetOfferingBowl)
                .ToArray();
            if (offeringBowls.Length != 1)
            {
                MarkQueenDungeonReferenceCaptureFailed(
                    $"Dungeon room '{QueenDungeonAltarSupport.RoomPrefabName}' contains " +
                    $"{offeringBowls.Length} matching '{QueenDungeonAltarSupport.OfferingBowlPrefabName}' components; expected exactly one. " +
                    $"The '{QueenDungeonAltarSupport.LocationPrefabName}' altar reference could not be captured.");
                return null;
            }

            _queenDungeonReferenceDefinition = ConvertReferenceOfferingBowl(
                AltarRuntime.CaptureOfferingBowlSnapshot(offeringBowls[0]));
            return _queenDungeonReferenceDefinition;
        }
        catch (Exception ex)
        {
            MarkQueenDungeonReferenceCaptureFailed(
                $"Dungeon room '{QueenDungeonAltarSupport.RoomPrefabName}' failed to load. " +
                $"{FormatException(ex)} The '{QueenDungeonAltarSupport.LocationPrefabName}' altar reference will be retried.");
            return null;
        }
        finally
        {
            roomData.m_prefab.Release();
        }
    }

    private static void MarkQueenDungeonReferenceCaptureFailed(string message)
    {
        _queenDungeonReferenceCaptureFailed = true;
        WarnQueenDungeonReference(message);
    }

    private static void WarnQueenDungeonReference(string message)
    {
        if (_queenDungeonReferenceWarningLogged)
        {
            return;
        }

        _queenDungeonReferenceWarningLogged = true;
        BossRulesPlugin.BossRulesLogger.LogWarning(message);
    }

    private static AltarOfferingBowlDefinition ConvertReferenceOfferingBowl(
        OfferingBowlSnapshot snapshot,
        string? path = null)
    {
        return new AltarOfferingBowlDefinition
        {
            Path = path,
            BossItem = snapshot.BossItem.Length == 0 ? null : snapshot.BossItem,
            BossItems = snapshot.BossItems == 1 ? null : snapshot.BossItems,
            BossPrefab = snapshot.BossPrefab.Length == 0 ? null : snapshot.BossPrefab,
            ItemPrefab = snapshot.ItemPrefab.Length == 0 ? null : snapshot.ItemPrefab,
            SetGlobalKey = string.IsNullOrWhiteSpace(snapshot.SetGlobalKey) ? null : snapshot.SetGlobalKey,
            RenderSpawnAreaGizmos = snapshot.RenderSpawnAreaGizmos ? true : null,
            AlertOnSpawn = snapshot.AlertOnSpawn ? true : null,
            SpawnBossDelay = IsReferenceDefault(snapshot.SpawnBossDelay, 5f) ? null : snapshot.SpawnBossDelay,
            SpawnBossDistance = RangeFormatting.FromReference(snapshot.SpawnBossMinDistance, snapshot.SpawnBossMaxDistance, 0f, 40f),
            SpawnBossMaxYDistance = IsReferenceDefault(snapshot.SpawnBossMaxYDistance, 9999f) ? null : snapshot.SpawnBossMaxYDistance,
            GetSolidHeightMargin = snapshot.GetSolidHeightMargin == 1000 ? null : snapshot.GetSolidHeightMargin,
            EnableSolidHeightCheck = snapshot.EnableSolidHeightCheck ? null : false,
            SpawnPointClearingRadius = IsReferenceDefault(snapshot.SpawnPointClearingRadius, 0f) ? null : snapshot.SpawnPointClearingRadius,
            SpawnYOffset = IsReferenceDefault(snapshot.SpawnYOffset, 1f) ? null : snapshot.SpawnYOffset,
            UseItemStands = snapshot.UseItemStands ? true : null,
            ItemStandPrefix = string.IsNullOrWhiteSpace(snapshot.ItemStandPrefix) ? null : snapshot.ItemStandPrefix,
            ItemStandMaxRange = IsReferenceDefault(snapshot.ItemStandMaxRange, 20f) ? null : snapshot.ItemStandMaxRange,
            RespawnMinutes = null
        };
    }

    private static AltarReferenceItemStandDefinition ConvertReferenceItemStand(Transform root, ItemStand itemStand)
    {
        ItemStandSnapshot snapshot = AltarRuntime.CaptureItemStandSnapshot(itemStand);
        return new AltarReferenceItemStandDefinition
        {
            Path = AltarRuntime.GetRelativePath(root, itemStand.transform),
            CanBeRemoved = snapshot.CanBeRemoved ? null : false,
            AutoAttach = snapshot.AutoAttach ? true : null,
            OrientationType = string.IsNullOrWhiteSpace(snapshot.OrientationType) || snapshot.OrientationType == ItemStand.Orientation.Vertical.ToString() ? null : snapshot.OrientationType,
            SupportedTypes = snapshot.SupportedTypes.Count == 0 ? null : new FlowStringListDefinition(snapshot.SupportedTypes),
            SupportedItems = snapshot.SupportedItems.Count == 0 ? null : new FlowStringListDefinition(snapshot.SupportedItems),
            UnsupportedItems = snapshot.UnsupportedItems.Count == 0 ? null : new FlowStringListDefinition(snapshot.UnsupportedItems),
            PowerActivationDelay = IsReferenceDefault(snapshot.PowerActivationDelay, 2f) ? null : snapshot.PowerActivationDelay,
            GuardianPower = string.IsNullOrWhiteSpace(snapshot.GuardianPower) ? null : snapshot.GuardianPower
        };
    }

    private static bool IsReferenceDefault(float actual, float expected)
    {
        return Math.Abs(actual - expected) < 0.0001f;
    }

    // The same targets drive both the fingerprint and the scan. Registration order
    // matters only for duplicate names, which GetScanTargets already resolved.
    private static string? GetReferenceInputs(List<ScanTarget> targets, bool partial)
    {
        try
        {
            StringBuilder inputs = new("altar-reference-v1\n");
            inputs.AppendLine(global::Version.CurrentVersion.ToString());
            inputs.AppendLine(partial ? PartialReferenceHeader : "full");
            foreach (var plugin in Chainloader.PluginInfos.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                inputs.Append("plugin:").Append(plugin.Key).Append(':')
                    .AppendLine(plugin.Value.Instance?.GetType().Module.ModuleVersionId.ToString());
            }
            foreach (var (location, name) in targets.OrderBy(target => target.Name, StringComparer.Ordinal))
            {
                inputs.Append("location:").Append(location.m_prefab.m_assetID.ToString()).Append(':').AppendLine(name);
            }
            return Hash(inputs.ToString());
        }
        catch (Exception ex)
        {
            BossRulesPlugin.BossRulesLogger.LogWarning($"Cannot identify altar reference inputs. Scanning normally. {ex.Message}");
            return null;
        }
    }

    private static string StampPath(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, "cache", ".altar-reference.sha256");

    private static string Hash(string text)
    {
        using SHA256 sha = SHA256.Create();
        return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
    }

    private static bool IsReferenceCurrent(string path, string? inputs)
    {
        if (inputs == null || !File.Exists(path))
            return false;

        try
        {
            string stamp = StampPath(path);
            return File.Exists(stamp) && File.ReadAllText(stamp) == inputs + Hash(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            BossRulesPlugin.BossRulesLogger.LogWarning($"Cannot verify altar reference. Scanning normally. {ex.Message}");
            return false;
        }
    }

    private static void WriteReferenceConfigurationFile(string path, string content, string? inputs)
    {
        if (WriteIfChanged(path, content))
            BossRulesPlugin.BossRulesLogger.LogInfo($"Updated altar reference configuration at {path}.");

        // Only commit a successful export, even when different inputs produced identical YAML.
        if (inputs == null)
            return;
        try
        {
            string stamp = StampPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
            WriteIfChanged(stamp, inputs + Hash(content));
        }
        catch (Exception ex)
        {
            BossRulesPlugin.BossRulesLogger.LogWarning($"Cannot save altar reference stamp. {ex.Message}");
        }
    }

    private static bool WriteIfChanged(string path, string content)
    {
        bool exists = File.Exists(path);
        if (exists && File.ReadAllText(path) == content)
            return false;

        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, content, Encoding.UTF8);
            if (exists)
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
            return true;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
