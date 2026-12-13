using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Settings;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Settings;

public sealed class GetAppPreferencesHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IStartupRegistrationService startupRegistration)
    : IRequestHandler<GetAppPreferencesQuery, Result<AppPreferencesDto>>
{
    internal const bool DefaultMinimizeToTray = true;
    internal const bool DefaultStartWithWindows = false;
    internal const bool DefaultStartMaximized = true;

    private static readonly string[] PreferenceKeys =
    [
        SievraConstants.AppSettingKeys.MinimizeToTray,
        SievraConstants.AppSettingKeys.StartWithWindows,
        SievraConstants.AppSettingKeys.StartMaximized
    ];

    public async Task<Result<AppPreferencesDto>> HandleAsync(
        GetAppPreferencesQuery request,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var settings = await db.AppSettings
            .AsNoTracking()
            .Where(s => PreferenceKeys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => s.Value, StringComparer.OrdinalIgnoreCase, ct)
            .ConfigureAwait(false);

        var minimizeToTray = ParseBool(settings, SievraConstants.AppSettingKeys.MinimizeToTray, DefaultMinimizeToTray);
        var startMaximized = ParseBool(settings, SievraConstants.AppSettingKeys.StartMaximized, DefaultStartMaximized);

        var isStartupSupported = startupRegistration.IsSupported;
        var startWithWindows = isStartupSupported && startupRegistration.IsEnabled();

        return Result<AppPreferencesDto>.Success(new AppPreferencesDto(
            MinimizeToTray: minimizeToTray,
            StartWithWindows: startWithWindows,
            StartMaximized: startMaximized,
            IsStartupRegistrationSupported: isStartupSupported));
    }

    private static bool ParseBool(IReadOnlyDictionary<string, string> settings, string key, bool defaultValue)
    {
        if (settings.TryGetValue(key, out var raw) && bool.TryParse(raw, out var parsed))
        {
            return parsed;
        }

        return defaultValue;
    }
}
