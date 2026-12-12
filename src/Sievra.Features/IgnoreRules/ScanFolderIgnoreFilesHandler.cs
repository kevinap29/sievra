using Sievra.Contracts;
using Sievra.Contracts.IgnoreRules;
using Sievra.Infrastructure.Filtering;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.IgnoreRules;

public sealed class ScanFolderIgnoreFilesHandler(IGitignoreToRcloneCompiler filterCompiler)
    : IRequestHandler<ScanFolderIgnoreFilesQuery, Result<FolderIgnoreScanDto>>
{
    public Task<Result<FolderIgnoreScanDto>> HandleAsync(
        ScanFolderIgnoreFilesQuery request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.LocalPath))
        {
            return Task.FromResult(Result<FolderIgnoreScanDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Local folder path is required."));
        }

        var normalizedPath = Path.GetFullPath(request.LocalPath.Trim());
        if (!Directory.Exists(normalizedPath))
        {
            return Task.FromResult(Result<FolderIgnoreScanDto>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"Directory '{normalizedPath}' does not exist."));
        }

        var compiled = filterCompiler.Compile(
            normalizedPath,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: SievraConstants.SupportedIgnoreFiles,
            enabledPresets: [],
            customRules: []);

        var dto = new FolderIgnoreScanDto(
            LocalPath: normalizedPath,
            DetectedFiles: compiled.DetectedFiles,
            PreviewFilterText: compiled.FilterText,
            TotalRuleCount: compiled.Rules.Count);

        return Task.FromResult(Result<FolderIgnoreScanDto>.Success(dto));
    }
}
