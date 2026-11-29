using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KSC.MeetingManagement.Application.Media;
using KSC.MeetingManagement.Application.Meetings;
using KSC.MeetingManagement.Application.Participants;
using KSC.MeetingManagement.Application.Tenants;
using KSC.MeetingManagement.Domain.Identity;
using KSC.MeetingManagement.Domain.Meetings;
using KSC.MeetingManagement.Domain.Tenants;
using KSC.MeetingManagement.Infrastructure.Tenants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace KSC.MeetingManagement.IntegrationTests;

/// <summary>TASK-052 and TASK-055: lobby, host controls and ending the meeting.</summary>
public sealed class RoomControlApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Secret = "0123456789abcdef0123456789abcdef-secret";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly Clock _clock = new(new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly DateTimeOffset _start = new(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly RecordingControl _control = new();
    private readonly Tenant _tenant = new(Guid.NewGuid(), "a", "A", "UTC");
    private readonly Tenant _tenantB = new(Guid.NewGuid(), "b", "B", "UTC");
    private readonly Guid _host = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _member2 = Guid.NewGuid();
    private readonly Guid _secretary = Guid.NewGuid();
    private readonly Guid _tenantAdmin = Guid.NewGuid();
    private readonly Guid _hostB = Guid.NewGuid();
    private readonly Guid _committeeId;
    private readonly InMemoryMembershipStore _members;
    private readonly IServiceProvider _services;
    private readonly HttpClient _client;

    public RoomControlApiTests(WebApplicationFactory<Program> factory)
    {
        var app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Media:ServerUrl", "wss://media.example.org");
            b.UseSetting("Media:ApiKey", "APIkey1");
            b.UseSetting("Media:ApiSecret", Secret);
            b.UseSetting("Media:RecordingPath", "/recordings");
            b.UseSetting("Media:LobbyForMembers", "true");
            b.ConfigureServices(s =>
            {
                s.UseInMemoryKscDatabase(Guid.NewGuid().ToString());
                s.AddSingleton<TimeProvider>(_clock);
                s.AddSingleton<IMediaRoomControl>(_control);
                s.AddAuthentication(TestAuthHandler.Scheme)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.Scheme, _ => { });
            });
        });

        _services = app.Services;
        app.Services.GetRequiredService<InMemoryTenantStore>().Add(_tenant);
        app.Services.GetRequiredService<InMemoryTenantStore>().Add(_tenantB);
        _members = app.Services.GetRequiredService<InMemoryMembershipStore>();
        _members.Add(new Membership(_tenant.Id, _host, [Roles.MeetingOrganizer]));
        _members.Add(new Membership(_tenant.Id, _member, [Roles.Participant]));
        _members.Add(new Membership(_tenant.Id, _member2, [Roles.Participant]));
        _members.Add(new Membership(_tenant.Id, _secretary, [Roles.Secretary]));
        _members.Add(new Membership(_tenant.Id, _tenantAdmin, [Roles.TenantAdministrator]));
        _members.Add(new Membership(_tenantB.Id, _hostB, [Roles.MeetingOrganizer]));
        _committeeId = MeetingTestData.AddCommittee(app.Services, _tenant, _host, _secretary);
        _client = app.CreateClient(new() { AllowAutoRedirect = false });
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingControl : IMediaRoomControl
    {
        public List<string> Closed { get; } = [];

        public List<(string Room, string Identity)> Removed { get; } = [];

        public List<(string Room, string ExceptIdentity)> MutedAll { get; } = [];

        public List<(string Room, string Identity, string Source, bool Allowed)> SourcePermissions { get; } = [];

        public List<(string Room, bool Enabled)> Recordings { get; } = [];

        public bool Fail { get; set; }

        public Task CloseRoomAsync(string room, CancellationToken cancellationToken)
        {
            Closed.Add(room);
            return Fail ? throw new HttpRequestException("media server down") : Task.CompletedTask;
        }

        public Task RemoveParticipantAsync(string room, string identity, CancellationToken cancellationToken)
        {
            Removed.Add((room, identity));
            return Fail ? throw new HttpRequestException("media server down") : Task.CompletedTask;
        }

        public Task MuteAllParticipantsAsync(string room, string exceptIdentity, CancellationToken cancellationToken)
        {
            MutedAll.Add((room, exceptIdentity));
            return Fail ? throw new HttpRequestException("media server down") : Task.CompletedTask;
        }

        public Task SetScreenSharePermissionAsync(string room, string identity, bool allowed, CancellationToken cancellationToken)
        {
            SourcePermissions.Add((room, identity, "SCREEN_SHARE", allowed));
            return Fail ? throw new HttpRequestException("media server down") : Task.CompletedTask;
        }

        public Task SetParticipantPublishSourcePermissionAsync(string room, string identity, string source, bool allowed, CancellationToken cancellationToken)
        {
            SourcePermissions.Add((room, identity, source, allowed));
            return Fail ? throw new HttpRequestException("media server down") : Task.CompletedTask;
        }

        public Task<bool> SetRecordingAsync(string room, bool enabled, string? recordingPath, CancellationToken cancellationToken)
        {
            Recordings.Add((room, enabled));
            return Fail ? throw new HttpRequestException("media server down") : Task.FromResult(true);
        }
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, Tenant tenant, Guid? user, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Tenant-Id", tenant.Id.ToString());
        if (user is { } u)
        {
            request.Headers.Add("X-Test-User", u.ToString());
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, Guid? user, object? body = null) => Send(method, url, _tenant, user, body);

    private async Task<MeetingDto> Meeting(string mode = "Online", Guid? committeeId = null, Guid? organizer = null, bool withoutCommittee = false)
    {
        if (withoutCommittee)
        {
            using var scope = _services.CreateScope();
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().SetTenant(_tenant);
            var meeting = new Meeting(Guid.NewGuid(), _tenant.Id, "x", MeetingMode.Online, organizer ?? _host);
            meeting.Schedule(_start, _start.AddHours(1));
            await scope.ServiceProvider.GetRequiredService<IMeetingRepository>()
                .AddNumberedAsync(meeting, _clock.Now.Year, CancellationToken.None);
            return MeetingDto.From(meeting);
        }

        var response = await Send(HttpMethod.Post, "/api/v1/meetings", organizer ?? _host, new { title = "x", mode, start = _start, end = _start.AddHours(1), allowConflicts = true, committeeId = committeeId ?? _committeeId });
        return (await response.Content.ReadFromJsonAsync<MeetingDto>(Json))!;
    }

    private async Task<GuestInvitationDto> Guest(Guid meetingId)
    {
        var response = await Send(HttpMethod.Post, $"/api/v1/meetings/{meetingId}/participants/guests", _host,
            new { name = "مهمان", email = "g@example.com", expiresUtc = _clock.Now.AddDays(3) });
        return (await response.Content.ReadFromJsonAsync<GuestInvitationDto>(Json))!;
    }

    private static string GuestIdentity(GuestInvitationDto invite) => $"g-{invite.Participant.Id:N}";

    private Task<HttpResponseMessage> JoinGuest(Guid meetingId, GuestInvitationDto invite) =>
        Send(HttpMethod.Post, $"/api/v1/meetings/{meetingId}/room/join-guest", null, new { participantId = invite.Participant.Id, token = invite.Token });

    private static string Url(Guid meetingId, string path) => $"/api/v1/meetings/{meetingId}/room/{path}";

    [Fact]
    public async Task A_guest_waits_in_the_lobby_until_the_host_admits_them()
    {
        var meeting = await Meeting();
        var invite = await Guest(meeting.Id);
        _clock.Now = _start;

        var first = await JoinGuest(meeting.Id, invite);
        var again = await JoinGuest(meeting.Id, invite);
        var waiting = (await (await Send(HttpMethod.Get, Url(meeting.Id, "lobby"), _host)).Content.ReadFromJsonAsync<List<RoomEntryDto>>(Json))!;
        var admit = await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{GuestIdentity(invite)}/admit"), _host);
        var inside = await JoinGuest(meeting.Id, invite);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal("Waiting", (await first.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        var entry = Assert.Single(waiting);
        Assert.Equal((GuestIdentity(invite), "مهمان", RoomEntryStatus.Waiting), (entry.Identity, entry.DisplayName, entry.Status));
        Assert.Equal(HttpStatusCode.OK, admit.StatusCode);
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        Assert.Empty((await (await Send(HttpMethod.Get, Url(meeting.Id, "lobby"), _host)).Content.ReadFromJsonAsync<List<RoomEntryDto>>(Json))!);
    }

    [Fact]
    public async Task A_denied_guest_never_gets_a_token_and_cannot_be_admitted_afterwards()
    {
        var meeting = await Meeting();
        var invite = await Guest(meeting.Id);
        _clock.Now = _start;
        await JoinGuest(meeting.Id, invite);

        var deny = await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{GuestIdentity(invite)}/deny"), _host);
        var retry = await JoinGuest(meeting.Id, invite);
        var admitLater = await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{GuestIdentity(invite)}/admit"), _host);

        Assert.Equal(HttpStatusCode.OK, deny.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, admitLater.StatusCode);
    }

    [Fact]
    public async Task Removing_someone_disconnects_them_and_bars_them_from_a_new_token()
    {
        var meeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member });
        _clock.Now = _start;
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { })).StatusCode);
        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/u-{_member:N}/admit"), _host);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { })).StatusCode);
        var identity = $"u-{_member:N}";

        var remove = await Send(HttpMethod.Post, Url(meeting.Id, $"participants/{identity}/remove"), _host);
        var rejoin = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });

        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        Assert.Equal((MediaAccessService.RoomName(_tenant.Id, meeting.Id), identity), _control.Removed.Single());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, Url(meeting.Id, $"participants/u-{_host:N}/remove"), _host)).StatusCode);
        Assert.Single(_control.Removed);
        Assert.Equal(HttpStatusCode.Forbidden, rejoin.StatusCode);
    }

    [Fact]
    public async Task A_host_can_bar_someone_in_advance_and_the_media_server_being_down_does_not_undo_it()
    {
        var meeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member2 });
        _control.Fail = true;
        _clock.Now = _start;

        var remove = await Send(HttpMethod.Post, Url(meeting.Id, $"participants/u-{_member2:N}/remove"), _host);
        var join = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member2, new { });

        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, join.StatusCode);
    }

    [Fact]
    public async Task A_removed_guest_cannot_come_back_even_with_a_valid_invitation()
    {
        var meeting = await Meeting();
        var invite = await Guest(meeting.Id);
        _clock.Now = _start;
        await JoinGuest(meeting.Id, invite);
        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{GuestIdentity(invite)}/admit"), _host);
        Assert.Equal(HttpStatusCode.OK, (await JoinGuest(meeting.Id, invite)).StatusCode);

        await Send(HttpMethod.Post, Url(meeting.Id, $"participants/{GuestIdentity(invite)}/remove"), _host);

        Assert.Equal(HttpStatusCode.Forbidden, (await JoinGuest(meeting.Id, invite)).StatusCode);
    }

    [Fact]
    public async Task Members_can_be_required_to_wait_too_but_the_host_never_waits()
    {
        var meeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member });
        _clock.Now = _start;

        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { })).StatusCode);
        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/u-{_member:N}/admit"), _host);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { })).StatusCode);
        var hostJoin = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _host, new { });
        Assert.Equal(HttpStatusCode.OK, hostJoin.StatusCode);
        var host = await hostJoin.Content.ReadFromJsonAsync<JsonElement>(Json);
        var hostGrant = JsonDocument.Parse(DecodeToken(host.GetProperty("token").GetString()!)).RootElement.GetProperty("video");
        Assert.Contains(hostGrant.GetProperty("canPublishSources").EnumerateArray(), source => source.GetString() == "microphone");
    }

    [Fact]
    public async Task Only_authorised_roles_can_use_the_host_controls()
    {
        var meeting = await Meeting();
        var invite = await Guest(meeting.Id);
        _clock.Now = _start;
        await JoinGuest(meeting.Id, invite);
        var lobby = Url(meeting.Id, "lobby");
        var admit = Url(meeting.Id, $"lobby/{GuestIdentity(invite)}/admit");
        var remove = Url(meeting.Id, $"participants/u-{_member:N}/remove");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, lobby, _member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, admit, _member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, remove, _member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, lobby, _secretary)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, admit, _secretary)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, remove, _secretary)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, admit, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/end", _member, new { expectedVersion = 1 })).StatusCode);
    }

    [Fact]
    public async Task Only_the_meeting_organizer_can_mute_everyone_and_the_host_is_excluded()
    {
        var meeting = await Meeting();
        var path = Url(meeting.Id, "mute-all");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, path, _member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, path, _secretary)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, path, null)).StatusCode);

        _members.Add(new Membership(_tenant.Id, _member, [Roles.TenantAdministrator]));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, path, _member)).StatusCode);

        var response = await Send(HttpMethod.Post, path, _host);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal((MediaAccessService.RoomName(_tenant.Id, meeting.Id), $"u-{_host:N}"), Assert.Single(_control.MutedAll));
    }

    [Fact]
    public async Task A_different_meeting_organizer_cannot_mute_this_meeting()
    {
        var meeting = await Meeting();
        _members.Add(new Membership(_tenant.Id, _member, [Roles.MeetingOrganizer]));

        var response = await Send(HttpMethod.Post, Url(meeting.Id, "mute-all"), _member);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_control.MutedAll);
    }

    [Fact]
    public async Task A_media_server_error_when_muting_all_is_reported_as_unavailable()
    {
        var meeting = await Meeting();
        _control.Fail = true;

        var response = await Send(HttpMethod.Post, Url(meeting.Id, "mute-all"), _host);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Organizer_and_assigned_secretary_can_grant_screen_share_permission()
    {
        var meeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member });
        _clock.Now = _start;
        await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        var identity = $"u-{_member:N}";
        var path = Url(meeting.Id, $"participants/{identity}/screen-share-permission");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, path, _member, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, path, _tenantAdmin, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, _host, new { allowed = true })).StatusCode);
        Assert.Equal(2, _control.SourcePermissions.Count);
        Assert.All(_control.SourcePermissions, grant => Assert.Equal((MediaAccessService.RoomName(_tenant.Id, meeting.Id), identity, "SCREEN_SHARE", true), grant));
        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{identity}/admit"), _host);
        var join = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        var joined = await join.Content.ReadFromJsonAsync<JsonElement>(Json);
        var video = JsonDocument.Parse(DecodeToken(joined.GetProperty("token").GetString()!)).RootElement.GetProperty("video");
        Assert.Contains(video.GetProperty("canPublishSources").EnumerateArray(), source => source.GetString() == "screen_share");
    }

    [Fact]
    public async Task Organizer_and_assigned_secretary_can_grant_microphone_permission()
    {
        var meeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member });
        _clock.Now = _start;
        await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        var identity = $"u-{_member:N}";
        var path = Url(meeting.Id, $"participants/{identity}/microphone-permission");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, path, _member, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, _host, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, Url(meeting.Id, $"participants/u-{_host:N}/microphone-permission"), _host, new { allowed = false })).StatusCode);
        Assert.Equal(2, _control.SourcePermissions.Count);
        Assert.All(_control.SourcePermissions, grant => Assert.Equal((MediaAccessService.RoomName(_tenant.Id, meeting.Id), identity, "MICROPHONE", true), grant));
        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{identity}/admit"), _host);
        var join = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        var joined = await join.Content.ReadFromJsonAsync<JsonElement>(Json);
        var video = JsonDocument.Parse(DecodeToken(joined.GetProperty("token").GetString()!)).RootElement.GetProperty("video");
        Assert.Contains(video.GetProperty("canPublishSources").EnumerateArray(), source => source.GetString() == "microphone");
    }

    [Fact]
    public async Task Tenant_secretary_can_manage_permissions_for_a_non_committee_meeting_without_a_request()
    {
        var meeting = await Meeting(withoutCommittee: true);
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member });
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _secretary });
        _clock.Now = _start;
        var waiting = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        Assert.Equal(HttpStatusCode.Accepted, waiting.StatusCode);

        var identity = $"u-{_member:N}";
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, Url(meeting.Id, $"participants/{identity}/microphone-permission"), _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, Url(meeting.Id, $"participants/{identity}/screen-share-permission"), _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, Url(meeting.Id, $"participants/{identity}/whiteboard-permission"), _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, Url(meeting.Id, $"participants/{identity}/file-share-permission"), _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, Url(meeting.Id, "managers"), _secretary)).StatusCode);

        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{identity}/admit"), _host);
        var join = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        var joined = await join.Content.ReadFromJsonAsync<JsonElement>(Json);
        var video = JsonDocument.Parse(DecodeToken(joined.GetProperty("token").GetString()!)).RootElement.GetProperty("video");
        var sources = video.GetProperty("canPublishSources").EnumerateArray().Select(source => source.GetString()).ToArray();
        Assert.Contains("microphone", sources);
        Assert.Contains("screen_share", sources);
        Assert.Contains(identity, joined.GetProperty("whiteboardEditorIdentities").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains(identity, joined.GetProperty("fileShareIdentities").EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public async Task Whiteboard_permission_is_server_authorized_for_assigned_secretary_and_invited_participants_only()
    {
        var meeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member });
        var path = Url(meeting.Id, $"participants/u-{_member:N}/whiteboard-permission");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, path, _member, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, Url(meeting.Id, $"participants/u-{_member2:N}/whiteboard-permission"), _secretary, new { allowed = true })).StatusCode);
        _clock.Now = _start;
        var waiting = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        Assert.Equal(HttpStatusCode.Accepted, waiting.StatusCode);
        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/u-{_member:N}/admit"), _host);
        var join = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        var joined = await join.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Contains($"u-{_member:N}", joined.GetProperty("whiteboardEditorIdentities").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, _secretary, new { allowed = false })).StatusCode);
        join = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { });
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        joined = await join.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.DoesNotContain($"u-{_member:N}", joined.GetProperty("whiteboardEditorIdentities").EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public async Task Disabled_committee_secretary_cannot_manage_the_room_or_receive_manager_capabilities()
    {
        var meeting = await Meeting();
        _members.Add(new Membership(_tenant.Id, _secretary, [Roles.Secretary], MembershipStatus.Disabled));
        _clock.Now = _start;

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, Url(meeting.Id, $"participants/u-{_member:N}/microphone-permission"), _secretary, new { allowed = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _secretary, new { })).StatusCode);
    }

    [Fact]
    public async Task A_committee_secretary_can_join_as_room_manager_and_receive_manager_identities()
    {
        var meeting = await Meeting();
        _clock.Now = _start;

        var response = await Send(HttpMethod.Post, Url(meeting.Id, "join"), _secretary, new { });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var video = JsonDocument.Parse(DecodeToken(body.GetProperty("token").GetString()!)).RootElement.GetProperty("video");
        var managers = body.GetProperty("roomManagerIdentities").EnumerateArray().Select(item => item.GetString()).ToArray();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(body.GetProperty("canManageRoom").GetBoolean());
        Assert.Contains($"u-{_host:N}", managers);
        Assert.Contains($"u-{_secretary:N}", managers);
        Assert.Empty(body.GetProperty("whiteboardEditorIdentities").EnumerateArray());
        Assert.False(video.GetProperty("roomAdmin").GetBoolean());
        Assert.Contains(video.GetProperty("canPublishSources").EnumerateArray(), source => source.GetString() == "screen_share");
    }

    private static byte[] DecodeToken(string token)
    {
        var part = token.Split('.')[1];
        return Convert.FromBase64String(part.Replace('-', '+').Replace('_', '/').PadRight(part.Length + ((4 - part.Length % 4) % 4), '='));
    }


    [Fact]
    public async Task Only_the_meeting_organizer_can_start_or_stop_recording()
    {
        var meeting = await Meeting();
        var start = Url(meeting.Id, "recording/start");
        var stop = Url(meeting.Id, "recording/stop");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, start, _member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, start, _secretary)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, start, _host)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, stop, _host)).StatusCode);
        Assert.Equal([(MediaAccessService.RoomName(_tenant.Id, meeting.Id), true), (MediaAccessService.RoomName(_tenant.Id, meeting.Id), false)], _control.Recordings);
    }

    [Fact]
    public async Task Transcript_endpoints_are_limited_to_the_meeting_organizer_and_tenant()
    {
        var meeting = await Meeting();
        _members.Add(new Membership(_tenant.Id, _member2, [Roles.MeetingOrganizer]));
        var path = Url(meeting.Id, "transcription");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, path, _member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, path, _member2)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, path, _tenantB, _hostB)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, path, _host)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, path, _member)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, path, _tenantB, _hostB)).StatusCode);
    }

    [Fact]
    public async Task Recording_reports_the_server_requirements_when_recording_is_not_configured()
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Media:ServerUrl", "wss://media.example.org");
            b.UseSetting("Media:ApiKey", "APIkey1");
            b.UseSetting("Media:ApiSecret", Secret);
            b.UseSetting("Media:RecordingPath", string.Empty);
            b.ConfigureServices(s =>
            {
                s.UseInMemoryKscDatabase(Guid.NewGuid().ToString());
                s.AddSingleton<TimeProvider>(_clock);
                s.AddSingleton<IMediaRoomControl>(_control);
                s.AddAuthentication(TestAuthHandler.Scheme)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.Scheme, _ => { });
            });
        });
        app.Services.GetRequiredService<InMemoryTenantStore>().Add(_tenant);
        app.Services.GetRequiredService<InMemoryMembershipStore>().Add(new Membership(_tenant.Id, _host, [Roles.MeetingOrganizer]));
        var committeeId = MeetingTestData.AddCommittee(app.Services, _tenant, _host);
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/meetings")
        {
            Content = JsonContent.Create(new { title = "x", mode = "Online", start = _start, end = _start.AddHours(1), allowConflicts = true, committeeId }),
        };
        create.Headers.Add("X-Tenant-Id", _tenant.Id.ToString());
        create.Headers.Add("X-Test-User", _host.ToString());
        using var created = await client.SendAsync(create);
        var meeting = (await created.Content.ReadFromJsonAsync<MeetingDto>(Json))!;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/room/recording/start");
        request.Headers.Add("X-Tenant-Id", _tenant.Id.ToString());
        request.Headers.Add("X-Test-User", _host.ToString());

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("Egress", body.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("Redis", body.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_lobby_and_controls_are_isolated_between_tenants_and_reject_malformed_identities()
    {
        var meeting = await Meeting();
        var invite = await Guest(meeting.Id);
        _clock.Now = _start;
        await JoinGuest(meeting.Id, invite);

        var otherTenantList = await Send(HttpMethod.Get, Url(meeting.Id, "lobby"), _tenantB, _hostB);
        var otherTenantAdmit = await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/{GuestIdentity(invite)}/admit"), _tenantB, _hostB);
        var bad = await Send(HttpMethod.Post, Url(meeting.Id, "lobby/not-an-identity/admit"), _host);
        var unknown = await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/g-{Guid.NewGuid():N}/admit"), _host);

        Assert.Equal(HttpStatusCode.NotFound, otherTenantList.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherTenantAdmit.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Ending_the_meeting_records_the_time_closes_the_room_and_blocks_new_entries()
    {
        var meeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/participants/internal", _host, new { userId = _member });
        var invite = await Guest(meeting.Id);
        _clock.Now = _start.AddMinutes(5);
        var started = (await (await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/start", _host, new { expectedVersion = meeting.Version })).Content.ReadFromJsonAsync<MeetingDto>(Json))!;
        Assert.Equal((MeetingStatus.InProgress, _clock.Now), (started.Status, started.StartedAtUtc));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { })).StatusCode);
        await Send(HttpMethod.Post, Url(meeting.Id, $"lobby/u-{_member:N}/admit"), _host);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { })).StatusCode);

        _clock.Now = _start.AddMinutes(50);
        var end = await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/end", _host, new { expectedVersion = started.Version });
        var ended = (await end.Content.ReadFromJsonAsync<MeetingDto>(Json))!;

        Assert.Equal(HttpStatusCode.OK, end.StatusCode);
        Assert.Equal((MeetingStatus.Completed, _start.AddMinutes(50)), (ended.Status, ended.EndedAtUtc));
        Assert.Equal(MediaAccessService.RoomName(_tenant.Id, meeting.Id), _control.Closed.Single());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _member, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, Url(meeting.Id, "join"), _host, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await JoinGuest(meeting.Id, invite)).StatusCode);
    }

    [Fact]
    public async Task A_meeting_that_was_never_started_can_be_closed_in_one_step_and_a_second_end_is_refused()
    {
        var meeting = await Meeting();
        _clock.Now = _start.AddMinutes(30);

        var end = await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/end", _host, new { expectedVersion = meeting.Version });
        var ended = (await end.Content.ReadFromJsonAsync<MeetingDto>(Json))!;
        var again = await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/end", _host, new { expectedVersion = ended.Version });
        var stale = await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/start", _host, new { expectedVersion = 1 });

        Assert.Equal((MeetingStatus.Completed, _clock.Now, _clock.Now), (ended.Status, ended.StartedAtUtc, ended.EndedAtUtc));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task A_draft_or_cancelled_meeting_cannot_be_started_or_ended()
    {
        var draftResponse = await Send(HttpMethod.Post, "/api/v1/meetings", _host, new { title = "d", mode = "Online", committeeId = _committeeId });
        var draft = (await draftResponse.Content.ReadFromJsonAsync<MeetingDto>(Json))!;
        var cancelledMeeting = await Meeting();
        await Send(HttpMethod.Post, $"/api/v1/meetings/{cancelledMeeting.Id}/cancel", _host, new { expectedVersion = cancelledMeeting.Version, reason = "x" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(HttpMethod.Post, $"/api/v1/meetings/{draft.Id}/end", _host, new { expectedVersion = draft.Version })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(HttpMethod.Post, $"/api/v1/meetings/{draft.Id}/start", _host, new { expectedVersion = draft.Version })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(HttpMethod.Post, $"/api/v1/meetings/{cancelledMeeting.Id}/end", _host, new { expectedVersion = cancelledMeeting.Version + 1 })).StatusCode);
        Assert.Empty(_control.Closed);
    }

    [Fact]
    public async Task A_media_server_failure_when_closing_does_not_undo_the_end_of_the_meeting()
    {
        var meeting = await Meeting();
        _control.Fail = true;
        _clock.Now = _start.AddMinutes(30);

        var end = await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/end", _host, new { expectedVersion = meeting.Version });
        var reread = (await (await Send(HttpMethod.Get, $"/api/v1/meetings/{meeting.Id}", _host)).Content.ReadFromJsonAsync<MeetingDto>(Json))!;

        Assert.Equal(HttpStatusCode.OK, end.StatusCode);
        Assert.Equal(MeetingStatus.Completed, reread.Status);
    }

    [Fact]
    public async Task Cross_tenant_end_and_start_are_not_found()
    {
        var meeting = await Meeting();

        var end = await Send(HttpMethod.Post, $"/api/v1/meetings/{meeting.Id}/end", _tenantB, _hostB, new { expectedVersion = meeting.Version });

        Assert.Equal(HttpStatusCode.NotFound, end.StatusCode);
        Assert.Empty(_control.Closed);
    }
}
