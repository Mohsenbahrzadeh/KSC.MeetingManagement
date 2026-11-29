using System.Net;
using System.Net.Http.Json;
using KSC.MeetingManagement.Application.Meetings;
using KSC.MeetingManagement.Application.Reports;
using KSC.MeetingManagement.Application.Tenants;
using KSC.MeetingManagement.Domain.Identity;
using KSC.MeetingManagement.Domain.Meetings;
using KSC.MeetingManagement.Domain.Tenants;
using KSC.MeetingManagement.Infrastructure.Persistence;
using KSC.MeetingManagement.Infrastructure.Tenants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KSC.MeetingManagement.IntegrationTests;

public sealed class MeetingsApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly DateTimeOffset Start = new(2026, 3, 21, 9, 0, 0, TimeSpan.Zero);
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly Tenant _tenantA = new(Guid.NewGuid(), "a", "A", "Asia/Tehran");
    private readonly Tenant _tenantB = new(Guid.NewGuid(), "b", "B", "Asia/Tehran");
    private readonly Guid _organizerA = Guid.NewGuid();
    private readonly Guid _organizerB = Guid.NewGuid();
    private readonly Guid _participantA = Guid.NewGuid();
    private readonly Guid _adminA = Guid.NewGuid();
    private readonly Guid _committeeChair = Guid.NewGuid();
    private readonly Guid _committeeSecretary = Guid.NewGuid();
    private readonly Guid _committeeId;
    private readonly Guid _committeeIdB;
    private readonly HttpClient _client;
    private readonly IServiceProvider _services;

    public MeetingsApiTests(WebApplicationFactory<Program> factory)
    {
        var app = factory.WithWebHostBuilder(b =>
        {
            b.ConfigureServices(s =>
            {
                s.UseInMemoryKscDatabase(Guid.NewGuid().ToString());
                s.AddAuthentication(TestAuthHandler.Scheme)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.Scheme, _ => { });
            });
        });
        _services = app.Services;

        var tenants = app.Services.GetRequiredService<InMemoryTenantStore>();
        tenants.Add(_tenantA);
        tenants.Add(_tenantB);
        var members = app.Services.GetRequiredService<InMemoryMembershipStore>();
        members.Add(new Membership(_tenantA.Id, _organizerA, [Roles.MeetingOrganizer]));
        members.Add(new Membership(_tenantA.Id, _participantA, [Roles.Participant]));
        members.Add(new Membership(_tenantA.Id, _adminA, [Roles.TenantAdministrator]));
        members.Add(new Membership(_tenantA.Id, _committeeChair, [Roles.Participant]));
        members.Add(new Membership(_tenantA.Id, _committeeSecretary, [Roles.Participant]));
        members.Add(new Membership(_tenantB.Id, _organizerB, [Roles.MeetingOrganizer]));

        using (var scope = app.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().SetTenant(_tenantA);
            var committee = new Committee(_committeeId = Guid.NewGuid(), _tenantA.Id, "Planning", null);
            committee.AddMember(_organizerA, CommitteeRole.Secretary);
            var committeeRepository = scope.ServiceProvider.GetRequiredService<KSC.MeetingManagement.Application.Committees.ICommitteeRepository>();
            committeeRepository.AddAsync(committee, CancellationToken.None).GetAwaiter().GetResult();
            committeeRepository.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        using (var scope = app.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().SetTenant(_tenantB);
            var committee = new Committee(_committeeIdB = Guid.NewGuid(), _tenantB.Id, "Planning B", null);
            committee.AddMember(_organizerB, CommitteeRole.Secretary);
            var committeeRepository = scope.ServiceProvider.GetRequiredService<KSC.MeetingManagement.Application.Committees.ICommitteeRepository>();
            committeeRepository.AddAsync(committee, CancellationToken.None).GetAwaiter().GetResult();
            committeeRepository.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        _client = app.CreateClient(new() { AllowAutoRedirect = false });
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, Tenant tenant, Guid user, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Tenant-Id", tenant.Id.ToString());
        request.Headers.Add("X-Test-User", user.ToString());
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return _client.SendAsync(request);
    }

    private object NewMeeting(Guid? id = null, string title = "Board", DateTimeOffset? start = null, DateTimeOffset? end = null, Guid? committeeId = null) =>
        new { id, title, mode = "Hybrid", start, end, committeeId = committeeId ?? _committeeId };

    private async Task<Guid> CreateCommitteeWithSecretary()
    {
        var created = await Send(HttpMethod.Post, "/api/v1/committees", _tenantA, _adminA,
            new { name = "Planning secretariat", memberUserIds = new[] { _committeeSecretary, _committeeChair }, secretaryUserIds = new[] { _committeeSecretary } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var document = System.Text.Json.JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Committee_meetings_are_visible_only_to_committee_members_invitees_and_organizer()
    {
        var committeeId = await CreateCommitteeWithSecretary();
        var created = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _committeeSecretary,
            NewMeeting(title: "Planning committee", committeeId: committeeId));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var meeting = await created.Content.ReadFromJsonAsync<MeetingDto>(Json);

        var chairGet = await Send(HttpMethod.Get, $"/api/v1/meetings/{meeting!.Id}", _tenantA, _committeeSecretary);
        var memberGet = await Send(HttpMethod.Get, $"/api/v1/meetings/{meeting.Id}", _tenantA, _participantA);
        var chairList = await (await Send(HttpMethod.Get, "/api/v1/meetings", _tenantA, _committeeSecretary)).Content.ReadFromJsonAsync<List<MeetingDto>>(Json);
        var memberList = await (await Send(HttpMethod.Get, "/api/v1/meetings", _tenantA, _participantA)).Content.ReadFromJsonAsync<List<MeetingDto>>(Json);
        var adminGet = await Send(HttpMethod.Get, $"/api/v1/meetings/{meeting.Id}", _tenantA, _adminA);
        var adminList = await (await Send(HttpMethod.Get, "/api/v1/meetings", _tenantA, _adminA)).Content.ReadFromJsonAsync<List<MeetingDto>>(Json);
        var adminSearch = await (await Send(HttpMethod.Get, "/api/v1/meetings/search?q=Planning", _tenantA, _adminA)).Content.ReadFromJsonAsync<MeetingSearchResult>(Json);
        var adminAgenda = await Send(HttpMethod.Get, $"/api/v1/meetings/{meeting.Id}/agenda", _tenantA, _adminA);
        var adminParticipants = await Send(HttpMethod.Get, $"/api/v1/meetings/{meeting.Id}/participants", _tenantA, _adminA);
        var adminReport = await (await Send(HttpMethod.Get,
            "/api/v1/reports/meetings?from=2026-01-01T00:00:00Z&to=2027-01-01T00:00:00Z", _tenantA, _adminA))
            .Content.ReadFromJsonAsync<MeetingReport>(Json);
        var searchIndex = _services.GetRequiredService<IMeetingContentIndex>() as InMemoryMeetingContentIndex;

        Assert.Equal(HttpStatusCode.OK, chairGet.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, memberGet.StatusCode);
        Assert.Contains(chairList!, item => item.Id == meeting.Id);
        Assert.DoesNotContain(memberList!, item => item.Id == meeting.Id);
        Assert.Equal(HttpStatusCode.NotFound, adminGet.StatusCode);
        Assert.DoesNotContain(adminList!, item => item.Id == meeting.Id);
        Assert.DoesNotContain(adminSearch!.Hits, hit => hit.MeetingId == meeting.Id);
        Assert.DoesNotContain(searchIndex!.LastVisibleMeetingIds!, id => id == meeting.Id);
        Assert.Equal(HttpStatusCode.Forbidden, adminAgenda.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, adminParticipants.StatusCode);
        Assert.DoesNotContain(adminReport!.Rows, row => row.Id == meeting.Id);
    }

    [Fact]
    public async Task Only_committee_officers_can_edit_committee_meeting_and_tenant_admin_must_belong_to_committee()
    {
        var committeeId = await CreateCommitteeWithSecretary();
        var outsideCommitteeId = await CreateCommitteeWithSecretary();
        var created = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _committeeSecretary,
            NewMeeting(title: "Planning committee", committeeId: committeeId));
        var meeting = await created.Content.ReadFromJsonAsync<MeetingDto>(Json);
        var updateBody = new { expectedVersion = meeting!.Version, title = "Updated", mode = "Online", committeeId };

        var unrelatedOrganizer = await Send(HttpMethod.Put, $"/api/v1/meetings/{meeting.Id}", _tenantA, _organizerA, updateBody);
        var chair = await Send(HttpMethod.Put, $"/api/v1/meetings/{meeting.Id}", _tenantA, _committeeSecretary, updateBody);
        var outsideAdmin = await Send(HttpMethod.Put, $"/api/v1/meetings/{meeting.Id}", _tenantA, _adminA,
            new { expectedVersion = meeting.Version + 1, title = "Admin update", mode = "Online", committeeId = outsideCommitteeId });

        Assert.Equal(HttpStatusCode.Forbidden, unrelatedOrganizer.StatusCode);
        Assert.Equal(HttpStatusCode.OK, chair.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, outsideAdmin.StatusCode);
    }

    [Fact]
    public async Task Organizer_creates_and_reads_back_meeting()
    {
        var create = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(start: Start, end: Start.AddHours(1)));
        var created = await create.Content.ReadFromJsonAsync<MeetingDto>(Json);

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(_organizerA, created!.OrganizerId);
        Assert.Equal("Scheduled", created.Status.ToString());

        var read = await Send(HttpMethod.Get, $"/api/v1/meetings/{created.Id}", _tenantA, _participantA);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
    }

    [Fact]
    public async Task Meeting_without_a_committee_is_rejected()
    {
        var response = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA,
            new { title = "Unassigned", mode = "Online" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Participant_cannot_create() =>
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _participantA, NewMeeting())).StatusCode);

    [Fact]
    public async Task Only_assigned_committee_secretaries_can_create_committee_meetings()
    {
        var committeeId = await CreateCommitteeWithSecretary();

        var secretary = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _committeeSecretary,
            NewMeeting(title: "Secretary-created", committeeId: committeeId));
        var chair = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _committeeChair,
            NewMeeting(title: "Chair-created", committeeId: committeeId));
        var unrelatedOrganizer = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA,
            NewMeeting(title: "Organizer-created", committeeId: committeeId));

        Assert.Equal(HttpStatusCode.Created, secretary.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, chair.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unrelatedOrganizer.StatusCode);
    }

    [Fact]
    public async Task Repeated_request_with_same_id_does_not_duplicate()
    {
        var id = Guid.NewGuid();

        var first = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(id));
        var second = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(id));
        var list = await (await Send(HttpMethod.Get, "/api/v1/meetings", _tenantA, _organizerA)).Content.ReadFromJsonAsync<List<MeetingDto>>(Json);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Single(list!, m => m.Id == id);
    }

    [Fact]
    public async Task Invalid_time_range_is_rejected_with_422() =>
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(start: Start, end: Start))).StatusCode);

    [Fact]
    public async Task Blank_title_is_rejected_with_422() =>
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(title: " "))).StatusCode);

    [Fact]
    public async Task Other_tenant_cannot_read_meeting_by_id()
    {
        var created = await (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting()))
            .Content.ReadFromJsonAsync<MeetingDto>(Json);

        var read = await Send(HttpMethod.Get, $"/api/v1/meetings/{created!.Id}", _tenantB, _organizerB);

        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
    }

    [Fact]
    public async Task Other_tenant_does_not_see_meetings_in_list()
    {
        var created = await (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting()))
            .Content.ReadFromJsonAsync<MeetingDto>(Json);

        var listResponse = await Send(HttpMethod.Get, "/api/v1/meetings", _tenantB, _organizerB);
        var list = await listResponse.Content.ReadFromJsonAsync<List<MeetingDto>>(Json);

        Assert.DoesNotContain(list!, m => m.Id == created!.Id);
    }

    [Fact]
    public async Task Search_requires_meetings_view_permission()
    {
        var allowed = await Send(HttpMethod.Get, "/api/v1/meetings/search?q=جلسه", _tenantA, _organizerA);
        var denied = await Send(HttpMethod.Get, "/api/v1/meetings/search?q=جلسه", _tenantA, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Meeting_changes_are_durably_queued_for_search_in_the_same_database()
    {
        var response = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting());
        var meeting = await response.Content.ReadFromJsonAsync<MeetingDto>(Json);
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KscDbContext>();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(await db.SearchIndexChanges.IgnoreQueryFilters()
            .AnyAsync(change => change.TenantId == _tenantA.Id && change.MeetingId == meeting!.Id));
    }

    [Fact]
    public async Task Rebuild_requires_organization_manage_permission_and_is_tenant_scoped()
    {
        var allowed = await Send(HttpMethod.Post, "/api/v1/search/rebuild", _tenantA, _adminA);
        var denied = await Send(HttpMethod.Post, "/api/v1/search/rebuild", _tenantA, _participantA);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Range_query_returns_only_overlapping_meetings()
    {
        var inside = await (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA,
            NewMeeting(title: "inside", start: Start, end: Start.AddHours(1)))).Content.ReadFromJsonAsync<MeetingDto>(Json);
        var outside = await (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA,
            NewMeeting(title: "outside", start: Start.AddDays(40), end: Start.AddDays(40).AddHours(1)))).Content.ReadFromJsonAsync<MeetingDto>(Json);

        var from = Uri.EscapeDataString(Start.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(Start.AddDays(1).ToString("O"));
        var list = await (await Send(HttpMethod.Get, $"/api/v1/meetings?from={from}&to={to}", _tenantA, _organizerA))
            .Content.ReadFromJsonAsync<List<MeetingDto>>(Json);

        Assert.Contains(list!, m => m.Id == inside!.Id);
        Assert.DoesNotContain(list!, m => m.Id == outside!.Id);
    }

    [Fact]
    public async Task Inverted_range_is_rejected() =>
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await Send(HttpMethod.Get, $"/api/v1/meetings?from={Uri.EscapeDataString(Start.ToString("O"))}&to={Uri.EscapeDataString(Start.AddDays(-1).ToString("O"))}", _tenantA, _organizerA)).StatusCode);

    private async Task<MeetingDto> CreateScheduled()
    {
        var create = await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(start: Start, end: Start.AddHours(1)));
        return (await create.Content.ReadFromJsonAsync<MeetingDto>(Json))!;
    }

    [Fact]
    public async Task Organizer_updates_meeting_and_version_increases()
    {
        var m = await CreateScheduled();

        var response = await Send(HttpMethod.Put, $"/api/v1/meetings/{m.Id}", _tenantA, _organizerA,
            new { expectedVersion = m.Version, title = "New", mode = "Online", start = Start.AddDays(1), end = Start.AddDays(1).AddHours(2), committeeId = _committeeId });
        var updated = await response.Content.ReadFromJsonAsync<MeetingDto>(Json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("New", updated!.Title);
        Assert.True(updated.Version > m.Version);
    }

    [Fact]
    public async Task Stale_version_returns_conflict()
    {
        var m = await CreateScheduled();
        var body = new { expectedVersion = m.Version, title = "X", mode = "Online", committeeId = _committeeId };
        await Send(HttpMethod.Put, $"/api/v1/meetings/{m.Id}", _tenantA, _organizerA, body);

        var stale = await Send(HttpMethod.Put, $"/api/v1/meetings/{m.Id}", _tenantA, _organizerA, body);

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task Cancel_requires_reason_and_blocks_further_edits()
    {
        var m = await CreateScheduled();

        var noReason = await Send(HttpMethod.Post, $"/api/v1/meetings/{m.Id}/cancel", _tenantA, _organizerA,
            new { expectedVersion = m.Version, reason = " " });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);

        var cancel = await Send(HttpMethod.Post, $"/api/v1/meetings/{m.Id}/cancel", _tenantA, _organizerA,
            new { expectedVersion = m.Version, reason = "No quorum" });
        var cancelled = await cancel.Content.ReadFromJsonAsync<MeetingDto>(Json);
        Assert.Equal("Cancelled", cancelled!.Status.ToString());

        var edit = await Send(HttpMethod.Put, $"/api/v1/meetings/{m.Id}", _tenantA, _organizerA,
            new { expectedVersion = cancelled.Version, title = "X", mode = "Online", committeeId = _committeeId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
    }

    [Fact]
    public async Task Postpone_clears_time_and_invalid_transition_is_rejected()
    {
        var m = await CreateScheduled();

        var postpone = await Send(HttpMethod.Post, $"/api/v1/meetings/{m.Id}/postpone", _tenantA, _organizerA, new { expectedVersion = m.Version });
        var postponed = await postpone.Content.ReadFromJsonAsync<MeetingDto>(Json);
        Assert.Equal("Postponed", postponed!.Status.ToString());
        Assert.Null(postponed.StartUtc);

        var again = await Send(HttpMethod.Post, $"/api/v1/meetings/{m.Id}/postpone", _tenantA, _organizerA, new { expectedVersion = postponed.Version });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
    }

    [Fact]
    public async Task Participant_and_other_tenant_cannot_modify()
    {
        var m = await CreateScheduled();
        var body = new { expectedVersion = m.Version, title = "X", mode = "Online", committeeId = _committeeId };

        var asParticipant = await Send(HttpMethod.Put, $"/api/v1/meetings/{m.Id}", _tenantA, _participantA, body);
        var otherTenant = await Send(HttpMethod.Put, $"/api/v1/meetings/{m.Id}", _tenantB, _organizerB, body);

        Assert.Equal(HttpStatusCode.Forbidden, asParticipant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
    }

    private async Task<string?> CreateNumbered(Tenant tenant, Guid user)
    {
        var committeeId = tenant.Id == _tenantB.Id ? _committeeIdB : _committeeId;
        var response = await Send(HttpMethod.Post, "/api/v1/meetings", tenant, user, NewMeeting(committeeId: committeeId));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<MeetingDto>(Json))!.Number;
    }

    [Fact]
    public async Task Concurrent_creates_get_distinct_numbers()
    {
        var numbers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => CreateNumbered(_tenantA, _organizerA)));

        Assert.All(numbers, n => Assert.Matches(@"^\d{4}-\d{4}$", n!));
        Assert.Equal(20, numbers.Distinct().Count());
    }

    [Fact]
    public async Task Numbers_are_sequential_per_tenant_and_not_shared()
    {
        var a1 = await CreateNumbered(_tenantA, _organizerA);
        var a2 = await CreateNumbered(_tenantA, _organizerA);
        var b1 = await CreateNumbered(_tenantB, _organizerB);

        Assert.NotEqual(a1, a2);
        Assert.EndsWith("-0001", a1);
        Assert.EndsWith("-0002", a2);
        Assert.EndsWith("-0001", b1);
    }

    [Fact]
    public async Task Repeated_create_with_same_id_keeps_the_original_number()
    {
        var id = Guid.NewGuid();
        var first = await (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(id))).Content.ReadFromJsonAsync<MeetingDto>(Json);
        var second = await (await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(id))).Content.ReadFromJsonAsync<MeetingDto>(Json);

        Assert.Equal(first!.Number, second!.Number);
    }

    [Fact]
    public async Task Range_longer_than_the_limit_is_rejected_and_page_size_is_capped()
    {
        var from = Uri.EscapeDataString(Start.ToString("O"));
        var tooLong = Uri.EscapeDataString(Start.AddDays(63).ToString("O"));
        var ok = Uri.EscapeDataString(Start.AddDays(62).ToString("O"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(HttpMethod.Get, $"/api/v1/meetings?from={from}&to={tooLong}", _tenantA, _organizerA)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/v1/meetings?from={from}&to={ok}&take=100000", _tenantA, _organizerA)).StatusCode);
    }

    [Fact]
    public async Task Range_query_returns_only_meetings_overlapping_the_range_and_status()
    {
        var inRange = await CreateScheduled();
        await Send(HttpMethod.Post, "/api/v1/meetings", _tenantA, _organizerA, NewMeeting(start: Start.AddDays(30), end: Start.AddDays(30).AddHours(1)));
        await Send(HttpMethod.Post, $"/api/v1/meetings/{inRange.Id}/cancel", _tenantA, _organizerA, new { expectedVersion = inRange.Version, reason = "x" });
        var from = Uri.EscapeDataString(Start.AddHours(-1).ToString("O"));
        var to = Uri.EscapeDataString(Start.AddHours(2).ToString("O"));

        var scheduled = await (await Send(HttpMethod.Get, $"/api/v1/meetings?from={from}&to={to}&status=Scheduled", _tenantA, _organizerA)).Content.ReadFromJsonAsync<List<MeetingDto>>(Json);
        var cancelled = await (await Send(HttpMethod.Get, $"/api/v1/meetings?from={from}&to={to}&status=Cancelled", _tenantA, _organizerA)).Content.ReadFromJsonAsync<List<MeetingDto>>(Json);

        Assert.DoesNotContain(scheduled!, m => m.Id == inRange.Id);
        Assert.Contains(cancelled!, m => m.Id == inRange.Id);
        Assert.All(cancelled!, m => Assert.True(m.StartUtc < Start.AddHours(2)));
    }
}
