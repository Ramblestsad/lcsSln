namespace Todo.WebApi.Engagement;

public interface ITodoEngagementRedisService
{
    Task<double> IncrementTodoHotScoreAsync(long todoId);

    Task<IReadOnlyList<HotTodoScore>> GetTopHotTodoScoresAsync(int topN);

    Task<CheckInClaimResult> ClaimDailyCheckInAsync();

    Task<MonthlyCheckInSummary> GetMonthlyCheckInSummaryAsync(int year, int month);

    Task<long> SetTodoApplyStockAsync(long todoId, int stock);

    Task<ApplySlotResult> TryApplyTodoSlotAsync(long todoId, string ownerId);
}
