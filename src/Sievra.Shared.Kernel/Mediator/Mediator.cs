using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Sievra.Shared.Kernel.Mediator;

internal abstract class RequestHandlerWrapper<TResponse>
{
    public abstract Task<TResponse> HandleAsync(
        object request,
        IServiceProvider serviceProvider,
        CancellationToken ct);
}

internal sealed class RequestHandlerWrapperImpl<TRequest, TResponse> : RequestHandlerWrapper<TResponse>
    where TRequest : IRequest<TResponse>
{
    public override Task<TResponse> HandleAsync(
        object request,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        var typedRequest = (TRequest)request;
        var handler = serviceProvider.GetRequiredService<IRequestHandler<TRequest, TResponse>>();
        var behaviors = serviceProvider.GetServices<IPipelineBehavior<TRequest, TResponse>>().Reverse().ToList();

        Func<Task<TResponse>> pipeline = () => handler.HandleAsync(typedRequest, ct);

        foreach (var behavior in behaviors)
        {
            var next = pipeline;
            pipeline = () => behavior.HandleAsync(typedRequest, next, ct);
        }

        return pipeline();
    }
}

public sealed class Mediator(IServiceProvider serviceProvider) : IMediator
{
    private static readonly ConcurrentDictionary<(Type RequestType, Type ResponseType), object> WrapperCache = new();

    public Task<TResponse> SendAsync<TResponse>(
        IRequest<TResponse> request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var key = (request.GetType(), typeof(TResponse));
        var wrapper = (RequestHandlerWrapper<TResponse>)WrapperCache.GetOrAdd(key, static k =>
        {
            var wrapperType = typeof(RequestHandlerWrapperImpl<,>).MakeGenericType(k.RequestType, k.ResponseType);
            return Activator.CreateInstance(wrapperType)!;
        });

        return wrapper.HandleAsync(request, serviceProvider, ct);
    }
}
