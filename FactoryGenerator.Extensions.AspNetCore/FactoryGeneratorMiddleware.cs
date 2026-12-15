using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace FactoryGenerator.Extensions.AspNetCore;

internal sealed class FactoryGeneratorMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IContainer _container;

    public FactoryGeneratorMiddleware(RequestDelegate next, IContainer container)
    {
        _next = next;
        _container = container;
    }

    public async Task Invoke(HttpContext context)
    {
        var originalProvider = context.RequestServices;
        var requestContainer = new ServiceProviderAdapter(originalProvider, baseContainer: _container);
        var scope = _container is IContainerScopeFactory scopeFactory
            ? scopeFactory.BeginLifetimeScope(requestContainer)
            : _container.BeginLifetimeScope();
        var requestServices = new FactoryGeneratorServiceProvider(originalProvider, scope);
        context.RequestServices = requestServices;

        try
        {
            await _next(context);
        }
        finally
        {
            await requestServices.DisposeAsync();
            context.RequestServices = originalProvider;
        }
    }
}
