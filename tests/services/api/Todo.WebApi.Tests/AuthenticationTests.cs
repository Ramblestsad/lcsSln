using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Todo.DAL.Data;
using Xunit;

namespace Todo.WebApi.Tests;

public sealed class AuthenticationTests
{
    [Fact]
    public async Task RealBearerLogin_ProtectsPrivateTodos()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SignalR:UseRedisBackplane", "false");
            builder.UseSetting("Redis:ConnectionString", "localhost:6379");
            builder.UseSetting("ConnectionStrings:postgresWrite", "Host=localhost");
            builder.UseSetting("ConnectionStrings:postgresRead", "Host=localhost");
            builder.UseSetting("Jwt:Key", new string('x', 32));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDbContextOptionsConfiguration<ApplicationIdentityDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<ApplicationReadDbContext>>();
                services.AddDbContext<ApplicationIdentityDbContext>(o => o.UseSqlite(connection));
                services.AddDbContext<ApplicationReadDbContext>(o => o.UseSqlite(connection));
            });
        });
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ApplicationIdentityDbContext>().Database.EnsureCreatedAsync(ct);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        const string url = "/api/TodoItems";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/todo-engagement/checkin/claim", null, ct)).StatusCode);

        async Task Login(string userName)
        {
            var password = "example123";
            (await client.PostAsJsonAsync("/api/Auth/register", new { userName, password, email = userName + "@example.org" }, ct)).EnsureSuccessStatusCode();
            var response = await client.PostAsJsonAsync("/api/Auth/login", new { userName, password }, ct);
            var jwt = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("token").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        }

        await Login("alice");
        var created = await client.PostAsJsonAsync(url, new { name = "private" }, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var location = created.Headers.Location!;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(location, ct)).StatusCode);
        var page = await client.GetFromJsonAsync<JsonElement>(url, ct);
        Assert.Equal(200, page.GetProperty("statusCode").GetInt32());
        Assert.Equal(1, page.GetProperty("totalRecords").GetInt32());
        await Login("bob");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(location, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(location, ct)).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(url, ct)).GetProperty("totalRecords").GetInt32());
    }
}
