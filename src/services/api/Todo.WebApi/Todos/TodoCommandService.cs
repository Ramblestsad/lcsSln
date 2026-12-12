using Microsoft.EntityFrameworkCore;
using Todo.Auth;
using Todo.DAL.Data;
using Todo.DAL.Todos;
using Todo.WebApi.Todos.Contracts;

namespace Todo.WebApi.Todos;

public enum TodoCommandStatus
{
    Success,
    NotFound
}

public sealed class TodoCommandService(ApplicationIdentityDbContext dbContext, CurrentUser user)
    : ITodoCommandService
{
    public async Task<TodoResponse> CreateTodoItemAsync(SaveTodoRequest request,
        CancellationToken cancellationToken = default)
    {
        var item = new TodoItem
        {
            OwnerId = user.Id,
            Name = request.Name,
            Description = request.Description,
            Completed = request.Completed
        };
        dbContext.TodoItems.Add(item);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new TodoResponse(item.Id, item.Name, item.Description, item.Completed);
    }

    public async Task<TodoCommandStatus> UpdateTodoItemAsync(long id, SaveTodoRequest request,
        CancellationToken cancellationToken = default)
    {
        var affected = await dbContext.TodoItems
            .Where(x => x.Id == id && x.OwnerId == user.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Name, request.Name)
                .SetProperty(x => x.Description, request.Description)
                .SetProperty(x => x.Completed, request.Completed), cancellationToken);
        return affected == 0 ? TodoCommandStatus.NotFound : TodoCommandStatus.Success;
    }

    public async Task<TodoCommandStatus> DeleteTodoItemAsync(long id, CancellationToken cancellationToken = default)
    {
        var affected = await dbContext.TodoItems
            .Where(x => x.Id == id && x.OwnerId == user.Id)
            .ExecuteDeleteAsync(cancellationToken);
        return affected == 0 ? TodoCommandStatus.NotFound : TodoCommandStatus.Success;
    }
}
