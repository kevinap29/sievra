using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Settings;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Settings;

public sealed class UpdateAppPreferencesHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    ISystemClock clock,
    IStartupRegistrationService startupRegistration,
    IAppPreferencesRuntimeSync runtimeSync,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier)
    : IRequestHandler<UpdateAppPreferencesCommand, Result<AppPreferencesDto>>
{
    private static readonly string[] PreferenceKeys =
    [
        SievraConstants.AppSettingKeys.MinimizeToTray,
        SievraConstants.AppSettingKeys.StartWithWindows,
        SievraConstants.AppSettingKeys.StartMaximized
    ];

    public async Task<Result<AppPreferencesDto>> HandleAsync(
        UpdateAppPreferencesCommand request,
        CancellationToken ct = default)
    {
        var isStartupSupported = startupRegistration.IsSupported;
        var previousStartupEnabled = isStartupSupported && startupRegistration.IsEnabled();
        var startupChanged = false;
        var effectiveStartWithWindows = false;

        if (isStartupSupported)
        {
            var regResult = startupRegistration.SetEnabled(request.StartWithWindows);
            if (regResult.IsFailure)
            {
                logBuffer.Add(
                    SievraConstants.LogLevels.Warn,
                    $"Failed to update Start with Windows registration: {regResult.Error!.Message}");
                return Result<AppPreferencesDto>.Failure(regResult.Error!);
            }

            startupChanged = previousStartupEnabled != request.StartWithWindows;
            effectiveStartWithWindows = request.StartWithWindows;
        }
        else if (request.StartWithWindows)
        {
            return Result<AppPreferencesDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Start with Windows is not supported in this environment.");
        }

        var nowUtc = clock.UtcNow;
        var desiredValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [SievraConstants.AppSettingKeys.MinimizeToTray] = request.MinimizeToTray ? "true" : "false",
            [SievraConstants.AppSettingKeys.StartWithWindows] = effectiveStartWithWindows ? "true" : "false",
            [SievraConstants.AppSettingKeys.StartMaximized] = request.StartMaximized ? "true" : "false"
        };

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var existingRows = await db.AppSettings
                .Where(s => PreferenceKeys.Contains(s.Key))
                .ToDictionaryAsync(s => s.Key, StringComparer.OrdinalIgnoreCase, ct)
                .ConfigureAwait(false);

            foreach (var (key, value) in desiredValues)
            {
                if (existingRows.TryGetValue(key, out var existing))
                {
                    existing.Value = value;
                    existing.UpdatedUtc = nowUtc;
                }
                else
                {
                    db.AppSettings.Add(new AppSetting
                    {
                        Key = key,
                        Value = value,
                        UpdatedUtc = nowUtc
                    });
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (startupChanged)
            {
                try
                {
                    startupRegistration.SetEnabled(previousStartupEnabled);
                }
                catch
                {
                    // Best-effort rollback of OS startup registration on DB failure.
                }
            }

            throw;
        }

        var preferences = new AppPreferencesDto(
            MinimizeToTray: request.MinimizeToTray,
            StartWithWindows: effectiveStartWithWindows,
            StartMaximized: request.StartMaximized,
            IsStartupRegistrationSupported: isStartupSupported);

        runtimeSync.ApplyPreferences(preferences);
        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Updated app preferences (MinimizeToTray={preferences.MinimizeToTray}, StartWithWindows={preferences.StartWithWindows}, StartMaximized={preferences.StartMaximized}).");
        stateNotifier.NotifyStateChanged();

        return Result<AppPreferencesDto>.Success(preferences);
    }
}
