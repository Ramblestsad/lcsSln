using System.ComponentModel.DataAnnotations;

namespace Todo.WebApi.Engagement.Contracts;

public record SetApplyStockRequest(
    [property: Range(0, 1_000_000)] int Stock);
