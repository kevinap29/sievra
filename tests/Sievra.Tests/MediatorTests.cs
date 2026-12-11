using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts.DiskExplorer;
using Sievra.Contracts.IgnoreRules;
using Sievra.Contracts.Remotes;
using Sievra.Contracts.SyncExecution;
using Sievra.Contracts.SyncPairs;
using Sievra.Features.DiskExplorer;
using Sievra.Infrastructure;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Paths;

namespace Sievra.Tests;

public sealed class MediatorTests
{
    public sealed record PingQuery(string Payload, List<string> Trace) : IRequest<string>;

    public sealed class PingHandler : IRequestHandler<PingQuery, string>
    {
        public Task<string> HandleAsync(PingQuery request, CancellationToken ct = default)
        {
            request.Trace.Add("handler");
            return Task.FromResult($"pong:{request.Payload}");
        }
    }

    public sealed class OuterBehavior : IPipelineBehavior<PingQuery, string>
    {
        public async Task<string> HandleAsync(PingQuery request, Func<Task<string>> next, CancellationToken ct = default)
        {
            request.Trace.Add("outer:before");
            var res = await next();
            request.Trace.Add("outer:after");
            return res;
        }
    }

    public sealed class InnerBehavior : IPipelineBehavior<PingQuery, string>
    {
        public async Task<string> HandleAsync(PingQuery request, Func<Task<string>> next, CancellationToken ct = default)
        {
            request.Trace.Add("inner:before");
            var res = await next();
            request.Trace.Add("inner:after");
            return res;
        }
    }

    public sealed record BoomCommand() : IRequest<string>;

    public sealed class BoomHandler : IRequestHandler<BoomCommand, string>
    {
        public Task<string> HandleAsync(BoomCommand request, CancellationToken ct = default)
            => throw new InvalidOperationException("Original domain failure");
    }

    [Fact]
    public async Task TC03_Mediator_ExecutesPipelineBehaviorsInOrder_AndPreservesOriginalException()
    {
        var services = new ServiceCollection();
        services.AddCustomMediator();
        services.AddScoped<IRequestHandler<PingQuery, string>, PingHandler>();
        services.AddScoped<IPipelineBehavior<PingQuery, string>, OuterBehavior>();
        services.AddScoped<IPipelineBehavior<PingQuery, string>, InnerBehavior>();
        services.AddScoped<IRequestHandler<BoomCommand, string>, BoomHandler>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        var trace = new List<string>();
        var response = await mediator.SendAsync(new PingQuery("sievra", trace));

        Assert.Equal("pong:sievra", response);
        Assert.Equal(["outer:before", "inner:before", "handler", "inner:after", "outer:after"], trace);

        // Must throw original InvalidOperationException directly — NEVER wrapped in TargetInvocationException
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => mediator.SendAsync(new BoomCommand()));
        Assert.Equal("Original domain failure", ex.Message);
        Assert.IsNotType<TargetInvocationException>(ex);
    }

    [Fact]
    public void AddCustomMediator_ScansAll30FeatureHandlersSuccessfully()
    {
        using var workspace = new TempTestWorkspace();
        var services = new ServiceCollection();
        services.AddSingleton(workspace.AppPaths);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDbContextFactory<AppDbContext>(opt => opt.UseSqlite($"Data Source={workspace.AppPaths.DatabasePath}"));
        services.AddSievraInfrastructure();
        services.AddCustomMediator(typeof(GetDrivesHandler).Assembly);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;

        // Verify all 30 contracted CQRS handlers resolve cleanly from DI
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetDrivesQuery, Shared.Kernel.Primitives.Result<IReadOnlyList<DriveInfoDto>>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetDirectoryContentsQuery, Shared.Kernel.Primitives.Result<DirectoryContentsDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetRemotesQuery, Shared.Kernel.Primitives.Result<IReadOnlyList<RemoteDto>>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<AuthorizeGoogleDriveCommand, Shared.Kernel.Primitives.Result<OAuthTokenResultDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<AddOAuthRemoteCommand, Shared.Kernel.Primitives.Result<RemoteDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<AddSmbRemoteCommand, Shared.Kernel.Primitives.Result<RemoteDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<AddLocalRemoteCommand, Shared.Kernel.Primitives.Result<RemoteDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<UpdateRemoteCommand, Shared.Kernel.Primitives.Result<RemoteDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<TestRemoteConnectionCommand, Shared.Kernel.Primitives.Result<RemoteDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<BrowseRemoteFoldersQuery, Shared.Kernel.Primitives.Result<IReadOnlyList<RemoteFolderDto>>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<CreateRemoteFolderCommand, Shared.Kernel.Primitives.Result<RemoteFolderDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<DeleteRemoteCommand, Shared.Kernel.Primitives.Result>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetSyncPairsQuery, Shared.Kernel.Primitives.Result<IReadOnlyList<SyncPairDto>>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<CreateSyncPairCommand, Shared.Kernel.Primitives.Result<SyncPairDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<UpdateSyncPairCommand, Shared.Kernel.Primitives.Result<SyncPairDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<TogglePauseSyncPairCommand, Shared.Kernel.Primitives.Result<SyncPairDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<DeleteSyncPairCommand, Shared.Kernel.Primitives.Result>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<ScanFolderIgnoreFilesQuery, Shared.Kernel.Primitives.Result<FolderIgnoreScanDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetPairFilterSnapshotQuery, Shared.Kernel.Primitives.Result<CompiledFilterSnapshotDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<UpdateIgnoreRulesCommand, Shared.Kernel.Primitives.Result<CompiledFilterSnapshotDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<QuickToggleIgnoreItemCommand, Shared.Kernel.Primitives.Result<CompiledFilterSnapshotDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<TestFilterPathQuery, Shared.Kernel.Primitives.Result<PathTestResultDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<TriggerSyncCommand, Shared.Kernel.Primitives.Result>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<TriggerSyncAllCommand, Shared.Kernel.Primitives.Result<int>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<StopSyncJobCommand, Shared.Kernel.Primitives.Result>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<ToggleDaemonCommand, Shared.Kernel.Primitives.Result<DaemonStatusDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetDaemonStatusQuery, Shared.Kernel.Primitives.Result<DaemonStatusDto>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetDaemonLogsQuery, Shared.Kernel.Primitives.Result<IReadOnlyList<DaemonLogEntryDto>>>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<ClearDaemonLogsCommand, Shared.Kernel.Primitives.Result>>());
        Assert.NotNull(sp.GetRequiredService<IRequestHandler<GetSyncHistoryQuery, Shared.Kernel.Primitives.Result<IReadOnlyList<SyncLogSummaryDto>>>>());
    }
}
