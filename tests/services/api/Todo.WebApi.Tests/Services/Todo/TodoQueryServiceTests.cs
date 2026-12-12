using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Todo.Auth;
using Todo.DAL.Data;
using Todo.DAL.Todos;
using Todo.WebApi.Todos.Contracts;
using Todo.WebApi.Todos;
using Xunit;

namespace Todo.WebApi.Tests.Services.Todo;

public sealed class TodoQueryServiceTests
{
    [Fact]
    public async Task GetTodoItemsAsync_Should_Read_From_ReadContext_Only()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var writeContext = CreateWriteContext();
        await using var readContext = CreateReadContext();

        writeContext.TodoItems.Add(new TodoItem { OwnerId = "a", Id = 1, Name = "write-only", Completed = false });
        await writeContext.SaveChangesAsync(cancellationToken);

        readContext.TodoItems.Add(new TodoItem { OwnerId = "a", Id = 2, Name = "read-only", Completed = true });
        readContext.TodoItems.Add(new TodoItem { OwnerId = "a", Id = 3, Name = "read-second", Completed = false });
        readContext.TodoItems.Add(new TodoItem { OwnerId = "b", Id = 4, Name = "other" });
        await readContext.SaveChangesAsync(cancellationToken);

        var service = new TodoQueryService(readContext, new CurrentUser("a"));

        var result = await service.GetTodoItemsAsync(new PaginationFilter(1, 10), cancellationToken);

        result.TotalRecords.Should().Be(2);
        result.Items.Select(item => item.Name).Should().Equal("read-only", "read-second");
    }

    [Fact]
    public async Task GetTodoItemAsync_Should_Return_Null_When_Item_IsMissing_From_ReadContext()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var writeContext = CreateWriteContext();
        await using var readContext = CreateReadContext();

        writeContext.TodoItems.Add(new TodoItem { OwnerId = "a", Id = 10, Name = "write-only", Completed = false });
        await writeContext.SaveChangesAsync(cancellationToken);

        var service = new TodoQueryService(readContext, new CurrentUser("a"));

        var todoItem = await service.GetTodoItemAsync(10, cancellationToken);

        todoItem.Should().BeNull();
    }

    private static ApplicationIdentityDbContext CreateWriteContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationIdentityDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;

        var db = new ApplicationIdentityDbContext(options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        return db;
    }

    private static ApplicationReadDbContext CreateReadContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationReadDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;

        var db = new ApplicationReadDbContext(options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        return db;
    }
}
