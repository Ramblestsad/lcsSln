using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Todo.Auth;
using Todo.DAL.Todos;
using Todo.DAL.Data;
using Todo.WebApi.Todos.Contracts;

namespace Todo.WebApi.Todos;

public sealed record TodoQueryResult(List<TodoResponse> Items, int TotalRecords);

public sealed class TodoQueryService(ApplicationReadDbContext dbContext, CurrentUser user) : ITodoQueryService
{
    private IQueryable<TodoItem> Items => dbContext.TodoItems
        .Where(x => x.OwnerId == user.Id);

    private static readonly Expression<Func<TodoItem, TodoResponse>> ToResponse =
        x => new TodoResponse(x.Id, x.Name, x.Description, x.Completed);

    public async Task<TodoQueryResult> GetTodoItemsAsync(PaginationFilter paginationFilter,
        CancellationToken cancellationToken = default)
    {
        var count = await Items.CountAsync(cancellationToken);
        var offset = (paginationFilter.PageNumber - 1L) * paginationFilter.PageSize;
        if (offset >= count)
        {
            return new TodoQueryResult([], count);
        }

        var page = await Items.OrderBy(x => x.Id)
            .Skip((int)offset).Take(paginationFilter.PageSize).Select(ToResponse).ToListAsync(cancellationToken);
        return new TodoQueryResult(page, count);
    }

    public Task<TodoResponse?> GetTodoItemAsync(long id, CancellationToken cancellationToken = default)
        => Items.Where(x => x.Id == id).Select(ToResponse).SingleOrDefaultAsync(cancellationToken);
}
