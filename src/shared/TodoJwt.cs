using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

namespace Todo.Auth;

public sealed record CurrentUser(string Id);
public sealed record JwtSettings(SymmetricSecurityKey Key, string Issuer, string Audience);

public static class TodoJwt
{
    public static void AddTodoJwt(this IServiceCollection services, IConfiguration configuration,
        Action<JwtBearerOptions>? configure = null)
    {
        var key = configuration["Jwt:Key"];
        var issuer = configuration["Jwt:Issuer"];
        var audience = configuration["Jwt:Audience"];
        if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) < 32 ||
            string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience))
        {
            throw new InvalidOperationException("Set Jwt:Key (at least 32 bytes), Jwt:Issuer and Jwt:Audience.");
        }

        var settings = new JwtSettings(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), issuer, audience);
        services.AddSingleton(settings);
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = settings.Issuer,
                ValidAudience = settings.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = settings.Key,
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
            };
            configure?.Invoke(options);
        });
        services.AddAuthorization(options => options.DefaultPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireAssertion(ctx => !string.IsNullOrWhiteSpace(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)))
            .Build());
        services.AddHttpContextAccessor();
        services.AddScoped(sp => new CurrentUser(sp.GetRequiredService<IHttpContextAccessor>()
            .HttpContext!.User.FindFirstValue(ClaimTypes.NameIdentifier)!));
    }
}
