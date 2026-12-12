using System.ComponentModel.DataAnnotations;

namespace Todo.WebApi.Todos.Contracts;

public sealed record SaveTodoRequest(
    [property: Required, MaxLength(512)] string Name,
    [property: Length(8, 256)] string? Description = null,
    bool Completed = false);

public sealed record TodoResponse(long Id, string Name, string? Description, bool Completed);
