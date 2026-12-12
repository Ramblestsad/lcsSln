using Todo.WebApi.Todos.Contracts;

namespace Todo.WebApi.Infrastructure.Extensions;

public static class RequestContextServiceCollectionExtensions
{
    public static IServiceCollection AddTodoRequestContext(this IServiceCollection services)
    {
        services.AddScoped<IUriService, UriService>();

        return services;
    }
}
