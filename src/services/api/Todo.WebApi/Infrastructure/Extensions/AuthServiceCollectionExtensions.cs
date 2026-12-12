using Microsoft.AspNetCore.Identity;
using Todo.Auth;
using Todo.DAL.Data;

namespace Todo.WebApi.Infrastructure.Extensions;

public static class AuthServiceCollectionExtensions
{
    public static IServiceCollection AddTodoAuth(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services
            .AddIdentityCore<IdentityUser>()
            .AddSignInManager()
            .AddEntityFrameworkStores<ApplicationIdentityDbContext>();

        services.Configure<IdentityOptions>(options =>
        {
            options.Password.RequireDigit = true;
            options.Password.RequireLowercase = true;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequireUppercase = false;
            options.Password.RequiredLength = 6;
            options.Password.RequiredUniqueChars = 1;
        });

        services.AddTodoJwt(configuration, options =>
        {
            options.Events.OnMessageReceived = context =>
            {
                if (context.Request.Path.StartsWithSegments("/hubs/chat")
                    && context.Request.Query.TryGetValue("access_token", out var token))
                {
                    context.Token = token;
                }
                return Task.CompletedTask;
            };
        });
        return services;
    }
}
