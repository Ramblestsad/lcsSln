using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.IdentityModel.Tokens;
using Todo.WebApi.Auth.Contracts;
using Todo.Auth;
using Todo.WebApi.Infrastructure.Validation;

namespace Todo.WebApi.Auth;

public static class AuthEndpoints
{
    public static WebApplication MapAuthEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/Auth")
            .WithTags("Auth");

        group.MapPost("/register", RegisterAsync)
            .AllowAnonymous()
            .WithName("RegisterUser")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest);

        group.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .WithName("LoginUser")
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest);

        return app;
    }

    private static async Task<IResult> RegisterAsync(
        UserRegisterDetails? userData,
        UserManager<IdentityUser> userManager)
    {
        if (!RequestValidation.TryValidate(userData, out _))
        {
            return Results.BadRequest(new { Message = "User Registration Failed" });
        }

        var user = new IdentityUser { UserName = userData!.UserName, Email = userData.Email };
        var result = await userManager.CreateAsync(user, userData.Password);
        if (!result.Succeeded)
        {
            var modelState = new ModelStateDictionary();
            foreach (var error in result.Errors)
            {
                modelState.AddModelError(error.Code, error.Description);
            }

            return Results.BadRequest(new
            {
                Message = "User Registration Failed",
                Errors = modelState
            });
        }

        return Results.Ok(new { Message = "User Registration Successful" });
    }

    private static async Task<IResult> LoginAsync(
        UserLoginCredentials? userData,
        SignInManager<IdentityUser> signIn,
        JwtSettings settings)
    {
        if (!RequestValidation.TryValidate(userData, out _))
        {
            return Results.BadRequest(new { Message = "Login failed" });
        }

        var identityUser = await signIn.UserManager.FindByNameAsync(userData!.UserName);
        if (identityUser is null ||
            !(await signIn.CheckPasswordSignInAsync(identityUser, userData.Password, lockoutOnFailure: true)).Succeeded)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(new { Token = GenerateToken(settings, identityUser), Message = "Success" });
    }

    private static string GenerateToken(JwtSettings jwtSettings, IdentityUser identityUser)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim(JwtRegisteredClaimNames.Sub, identityUser.Id),
                new Claim(ClaimTypes.Name, identityUser.UserName!),
                new Claim(ClaimTypes.Email, identityUser.Email!)
            ]),
            Expires = DateTime.UtcNow.AddDays(15),
            SigningCredentials = new SigningCredentials(
                jwtSettings.Key, SecurityAlgorithms.HmacSha256Signature),
            Audience = jwtSettings.Audience,
            Issuer = jwtSettings.Issuer
        };

        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }
}
