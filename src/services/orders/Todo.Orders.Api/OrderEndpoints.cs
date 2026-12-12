using Todo.Auth;
using Todo.Orders.Contracts;

namespace Todo.Orders.Api;

public static class OrderEndpoints
{
    public static WebApplication MapOrderEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/orders")
            .WithTags("Orders")
            .RequireAuthorization();

        group.MapPost("/", CreateOrderAsync)
            .WithName("CreateOrder")
            .Produces<CreateOrderResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status409Conflict)
            .ProducesValidationProblem();
        group.MapGet("/{id:guid}", GetOrderAsync)
            .WithName("GetOrder")
            .Produces<OrderDetailsResponse>()
            .Produces(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> CreateOrderAsync(
        CreateOrderRequest? request,
        CurrentUser user,
        OrderService orderService,
        CancellationToken cancellationToken)
    {
        if (!RequestValidation.TryValidate(request, out var errors))
        {
            return Results.ValidationProblem(errors);
        }

        if (request!.ClientRequestId == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.ClientRequestId)] = ["A non-empty request UUID is required."]
            });
        }

        var response = await orderService.CreateAsync(user.Id, request, cancellationToken);
        if (response is null)
        {
            return Results.Conflict(new { Message = "This request ID was used with different order details." });
        }
        return Results.Created($"/api/orders/{response.OrderId}", response);
    }

    private static async Task<IResult> GetOrderAsync(
        Guid id,
        CurrentUser user,
        OrderService orderService,
        CancellationToken cancellationToken)
    {
        var response = await orderService.GetAsync(user.Id, id, cancellationToken);
        return response is null ? Results.NotFound() : Results.Ok(response);
    }
}
