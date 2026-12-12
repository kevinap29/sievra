using System.Text.Json;
using Sievra.Contracts;
using Sievra.Contracts.IgnoreRules;
using Sievra.Contracts.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;

namespace Sievra.Features.SyncPairs;

internal static class SyncPairMappingHelpers
{
    public static IReadOnlyList<string> ParseEnabledIgnoreTypes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return SievraConstants.SupportedIgnoreFiles;
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [.. SievraConstants.SupportedIgnoreFiles];
        }
        catch
        {
            return SievraConstants.SupportedIgnoreFiles;
        }
    }

    public static (CompiledFilterDocument Compiled, CompiledFilterSnapshotDto Snapshot) BuildFilterSnapshot(
        SyncPair pair,
        IGitignoreToRcloneCompiler compiler,
        bool useCache = false)
    {
        var enabledTypes = ParseEnabledIgnoreTypes(pair.EnabledIgnoreTypesJson);
        var enabledPresets = pair.IgnoreRules
            .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Preset)
            .Select(r => r.Pattern)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var customRules = pair.IgnoreRules
            .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Manual)
            .Select(r => r.Pattern)
            .ToList();

        var compiled = useCache
            ? compiler.CompileCached(
                pair.LocalPath,
                pair.AutoWatchIgnoreFiles,
                enabledTypes,
                enabledPresets,
                customRules)
            : compiler.Compile(
                pair.LocalPath,
                pair.AutoWatchIgnoreFiles,
                enabledTypes,
                enabledPresets,
                customRules);

        var hashChanged = pair.SavedFilterHash is not null
            && !string.Equals(pair.SavedFilterHash, compiled.Hash, StringComparison.Ordinal);

        var snapshot = new CompiledFilterSnapshotDto(
            SyncPairId: pair.Id,
            AutoWatchIgnoreFiles: pair.AutoWatchIgnoreFiles,
            EnabledIgnoreTypes: enabledTypes,
            DetectedFiles: compiled.DetectedFiles,
            EnabledPresets: enabledPresets,
            CustomRulesText: string.Join('\n', customRules),
            CompiledFilterText: compiled.FilterText,
            CurrentFilterHash: compiled.Hash,
            SavedFilterHash: pair.SavedFilterHash,
            HashChanged: hashChanged,
            ActiveRuleCount: compiled.Rules.Count);

        return (compiled, snapshot);
    }

    public static SyncPairDto ToDto(SyncPair pair, IGitignoreToRcloneCompiler compiler, bool useCache = false)
    {
        var (compiled, snapshot) = BuildFilterSnapshot(pair, compiler, useCache);
        var remoteFullPath = RclonePayloadBuilder.BuildRemoteFullPath(
            pair.StorageRemote.RcloneRemoteName,
            pair.StorageRemote.ProviderType,
            pair.StorageRemote.HostDisplay,
            pair.RemoteSubPath);

        var requiresResync = pair.RequiresResync
            || (string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase)
                && snapshot.HashChanged);

        var detectedNames = compiled.DetectedFiles.Select(f => f.FileName).ToList();

        return new SyncPairDto(
            Id: pair.Id,
            StorageRemoteId: pair.StorageRemoteId,
            RemoteDisplayName: pair.StorageRemote.DisplayName,
            RemoteFullPath: remoteFullPath,
            Name: pair.Name,
            LocalPath: pair.LocalPath,
            RemoteSubPath: pair.RemoteSubPath,
            Direction: pair.Direction,
            ConflictPolicy: pair.ConflictPolicy,
            InitialResyncMode: pair.InitialResyncMode,
            AutoWatchIgnoreFiles: pair.AutoWatchIgnoreFiles,
            EnabledIgnoreTypes: snapshot.EnabledIgnoreTypes,
            SyncIntervalMinutes: pair.SyncIntervalMinutes,
            IsEnabled: pair.IsEnabled,
            IsPaused: pair.IsPaused,
            RequiresResync: requiresResync,
            SavedFilterHash: pair.SavedFilterHash,
            CurrentFilterHash: compiled.Hash,
            FilterHashChanged: snapshot.HashChanged,
            LastStatus: pair.LastStatus,
            LastError: pair.LastError,
            LastSyncedUtc: pair.LastSyncedUtc,
            ActiveRuleCount: compiled.Rules.Count,
            DetectedIgnoreFileNames: detectedNames);
    }
}
