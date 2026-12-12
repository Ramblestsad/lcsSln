using Microsoft.EntityFrameworkCore;
using Todo.Auth;
using Todo.DAL.Data;
using Todo.WebApi.Todos;
using Xunit;

namespace Todo.WebApi.Tests.Services.Todo;

public sealed class TodoCommandServiceTests
{
    [Fact]
    public async Task OnlyOwnerCanUpdateAndDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new ApplicationIdentityDbContext(
            new DbContextOptionsBuilder<ApplicationIdentityDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        var owner = new TodoCommandService(db, new CurrentUser("a"));
        var other = new TodoCommandService(db, new CurrentUser("b"));
        var created = await owner.CreateTodoItemAsync(new("created"), ct);
        Assert.True(created.Id > 0);
        Assert.Equal(TodoCommandStatus.NotFound, await other.UpdateTodoItemAsync(created.Id, new("other"), ct));
        Assert.Equal(TodoCommandStatus.NotFound, await other.DeleteTodoItemAsync(created.Id, ct));
        Assert.Equal("created", await db.TodoItems.Select(x => x.Name).SingleAsync(ct));
        Assert.Equal(TodoCommandStatus.Success, await owner.UpdateTodoItemAsync(created.Id, new("updated"), ct));
        Assert.Equal("updated", await db.TodoItems.Select(x => x.Name).SingleAsync(ct));
        Assert.Equal(TodoCommandStatus.Success, await owner.DeleteTodoItemAsync(created.Id, ct));
        Assert.Equal(TodoCommandStatus.NotFound, await owner.UpdateTodoItemAsync(created.Id, new("missing"), ct));
        Assert.False(await db.TodoItems.AnyAsync(ct));
    }
}
