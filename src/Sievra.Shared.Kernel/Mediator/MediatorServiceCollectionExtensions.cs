using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Sievra.Shared.Kernel.Mediator;

public static class MediatorServiceCollectionExtensions
{
    public static IServiceCollection AddCustomMediator(
        this IServiceCollection services,
        params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IMediator, Mediator>();

        if (assemblies is null || assemblies.Length == 0)
        {
            return services;
        }

        var handlerInterfaceType = typeof(IRequestHandler<,>);
        var behaviorInterfaceType = typeof(IPipelineBehavior<,>);

        foreach (var assembly in assemblies.Distinct())
        {
            foreach (var type in assembly.GetTypes())
            {
                if (type.IsAbstract || type.IsInterface)
                {
                    continue;
                }

                var interfaces = type.GetInterfaces();

                if (type.IsGenericTypeDefinition)
                {
                    // Open-generic IPipelineBehavior<TRequest, TResponse>
                    var implementsOpenBehavior = interfaces.Any(i =>
                        i.IsGenericType && i.GetGenericTypeDefinition() == behaviorInterfaceType);

                    if (implementsOpenBehavior)
                    {
                        services.AddScoped(behaviorInterfaceType, type);
                    }

                    continue;
                }

                foreach (var iface in interfaces)
                {
                    if (!iface.IsGenericType)
                    {
                        continue;
                    }

                    var genericDef = iface.GetGenericTypeDefinition();
                    if (genericDef == handlerInterfaceType)
                    {
                        services.TryAddScoped(iface, type);
                    }
                    else if (genericDef == behaviorInterfaceType)
                    {
                        services.AddScoped(iface, type);
                    }
                }
            }
        }

        return services;
    }
}
