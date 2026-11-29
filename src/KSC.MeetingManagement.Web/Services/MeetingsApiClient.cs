using System.Net.Http.Json;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using KSC.MeetingManagement.Application.Meetings;
using KSC.MeetingManagement.Domain.Meetings;

namespace KSC.MeetingManagement.Web.Services;

public sealed record MeetingInput(string Title, string? Description, MeetingMode Mode, DateTimeOffset Start, DateTimeOffset End, bool AllowConflicts, Guid CommitteeId);

/// <summary>Typed client for the meetings REST API used by dialogs and the calendar.</summary>
public sealed class MeetingsApiClient(IHttpClientFactory httpClientFactory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private HttpClient Client => httpClientFactory.CreateClient(ApiMeetingCalendarDataProvider.ClientName);

    public Task<ApiResult<MeetingDto>> GetAsync(Guid id, CancellationToken cancellationToken) =>
        SendAsync(c => c.GetAsync(new Uri($"api/v1/meetings/{id}", UriKind.Relative), cancellationToken), cancellationToken);

    /// <summary>Creates a meeting. The client generates the id so a retried request cannot create a duplicate.</summary>
    public Task<ApiResult<MeetingDto>> CreateAsync(Guid id, MeetingInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return SendAsync(
            c => c.PostAsJsonAsync(
                new Uri("api/v1/meetings", UriKind.Relative),
                new { id, input.Title, input.Description, input.Mode, input.Start, input.End, input.AllowConflicts, input.CommitteeId },
                Json,
                cancellationToken),
            cancellationToken);
    }

    public Task<ApiResult<MeetingDto>> UpdateAsync(Guid id, long expectedVersion, MeetingInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return SendAsync(
            c => c.PutAsJsonAsync(
                new Uri($"api/v1/meetings/{id}", UriKind.Relative),
                new { expectedVersion, input.Title, input.Description, input.Mode, input.Start, input.End, input.AllowConflicts, input.CommitteeId },
                Json,
                cancellationToken),
            cancellationToken);
    }

    public Task<ApiResult<MeetingDto>> RescheduleAsync(Guid id, long expectedVersion, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken) =>
        SendAsync(
            c => c.PostAsJsonAsync(
                new Uri($"api/v1/meetings/{id}/reschedule", UriKind.Relative),
                new { expectedVersion, start, end, allowConflicts = false },
                Json,
                cancellationToken),
            cancellationToken);

    public Task<ApiResult<MeetingDto>> StartAsync(Guid id, long expectedVersion, CancellationToken cancellationToken) =>
        PostVersionAsync(id, "start", new { expectedVersion }, cancellationToken);

    public Task<ApiResult<MeetingDto>> EndAsync(Guid id, long expectedVersion, CancellationToken cancellationToken) =>
        PostVersionAsync(id, "end", new { expectedVersion }, cancellationToken);

    public Task<ApiResult<MeetingDto>> PostponeAsync(Guid id, long expectedVersion, CancellationToken cancellationToken) =>
        PostVersionAsync(id, "postpone", new { expectedVersion }, cancellationToken);

    public Task<ApiResult<MeetingDto>> CancelAsync(Guid id, long expectedVersion, string reason, CancellationToken cancellationToken) =>
        PostVersionAsync(id, "cancel", new { expectedVersion, reason }, cancellationToken);

    private Task<ApiResult<MeetingDto>> PostVersionAsync<TBody>(Guid id, string action, TBody body, CancellationToken cancellationToken) =>
        SendAsync(c => c.PostAsJsonAsync(new Uri($"api/v1/meetings/{id}/{action}", UriKind.Relative), body, Json, cancellationToken), cancellationToken);

    /// <summary>Lists meetings, optionally filtered by status, one page at a time.</summary>
    public Task<ApiResult<List<MeetingDto>>> ListAsync(MeetingStatus? status, int skip, int take, CancellationToken cancellationToken) =>
        ListAsync(null, null, status, skip, take, cancellationToken);

    /// <summary>Lists meetings overlapping a time range, optionally filtered by status, one page at a time.</summary>
    public Task<ApiResult<List<MeetingDto>>> ListAsync(
        DateTimeOffset? from, DateTimeOffset? to, MeetingStatus? status, int skip, int take, CancellationToken cancellationToken)
    {
        var query = $"skip={skip}&take={take}";
        if (from is { } start)
        {
            query += $"&from={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}";
        }

        if (to is { } end)
        {
            query += $"&to={Uri.EscapeDataString(end.ToString("O", CultureInfo.InvariantCulture))}";
        }

        if (status is { } value)
        {
            query += $"&status={value}";
        }

        return SendAsync<List<MeetingDto>>(
            c => c.GetAsync(new Uri($"api/v1/meetings?{query}", UriKind.Relative), cancellationToken),
            cancellationToken);
    }

    private Task<ApiResult<MeetingDto>> SendAsync(Func<HttpClient, Task<HttpResponseMessage>> send, CancellationToken cancellationToken) =>
        SendAsync<MeetingDto>(send, cancellationToken);

    private async Task<ApiResult<T>> SendAsync<T>(Func<HttpClient, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await send(Client);
            return await ApiResultReader.ReadAsync<T>(response, Json, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return ApiResult.Fail<T>(ApiErrorKind.Failure, ApiResultReader.GenericFailure);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult.Fail<T>(ApiErrorKind.Failure, ApiResultReader.GenericFailure);
        }
    }
}
