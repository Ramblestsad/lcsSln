using Todo.WebApi.Todos.Contracts;

namespace Todo.WebApi.Todos;

public interface ITodoCommandService
{
    Task<TodoResponse> CreateTodoItemAsync(SaveTodoRequest request, CancellationToken cancellationToken = default);

    Task<TodoCommandStatus> UpdateTodoItemAsync(
        long id,
        SaveTodoRequest request,
        CancellationToken cancellationToken = default);

    Task<TodoCommandStatus> DeleteTodoItemAsync(long id, CancellationToken cancellationToken = default);
}
