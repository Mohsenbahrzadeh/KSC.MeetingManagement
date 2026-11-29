using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using KSC.MeetingManagement.Web.Components.Pages;
using KSC.MeetingManagement.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace KSC.MeetingManagement.UnitTests;

public sealed class RoomTests : BunitContext, IAsyncLifetime
{
    private static readonly Guid MeetingId = Guid.NewGuid();

    private readonly FakeAuthServer _auth = new();
    private HttpStatusCode _joinStatus = HttpStatusCode.OK;
    private string _joinRole = "Host";
    private bool? _joinCanManageRoom;
    private string _meetingDescription = "مرور اولویت‌ها و تصمیم‌های باز";
    private int _joinCalls;
    private readonly List<RoomChatMessageDto> _chatMessages = [];
    private readonly Guid _currentUserId = Guid.NewGuid();

    public RoomTests()
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var handler = new RoomHandler(this);
        Services.AddSingleton<IHttpClientFactory>(new FakeFactory(handler));
        Services.AddSingleton<RoomApiClient>();
        Services.AddSingleton<AttachmentsApiClient>();
        Services.AddSingleton<MeetingsApiClient>();
        Services.AddSingleton<SessionState>(_ => new SessionState(new AuthApiClient(new FakeFactory(_auth)), new MemoryStore(), new FakeClock(_auth.Now)));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    private sealed class RoomHandler(RoomTests owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/room/join", StringComparison.Ordinal) == true)
            {
                owner._joinCalls++;
            }

            if (request.Method == HttpMethod.Get
                && request.RequestUri?.AbsolutePath == $"/api/v1/meetings/{MeetingId}")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"id":"{{MeetingId}}","title":"بررسی برنامهٔ فصل آینده","description":{{JsonSerializer.Serialize(owner._meetingDescription)}},"mode":"Online","status":"InProgress","startUtc":"2030-01-01T06:30:00Z","endUtc":"2030-01-01T07:30:00Z","organizerId":"{{owner._currentUserId}}","version":1,"number":"جلسه-۱۴۰"}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (request.RequestUri?.AbsolutePath.EndsWith("/chat", StringComparison.Ordinal) == true)
            {
                if (request.Method == HttpMethod.Get)
                {
                    var query = request.RequestUri.Query.TrimStart('?').Split('&');
                    var after = long.TryParse(query.FirstOrDefault(part => part.StartsWith("afterSequence=", StringComparison.Ordinal))?.Split('=').Last(), out var sequence) ? sequence : 0;
                    var page = owner._chatMessages.Where(message => message.Sequence > after).Take(100).ToList();
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(page), Encoding.UTF8, "application/json")
                    });
                }

                var body = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
                using var document = JsonDocument.Parse(body);
                var text = document.RootElement.GetProperty("text").GetString()!;
                var message = new RoomChatMessageDto(Guid.NewGuid(), owner._chatMessages.Count + 1, owner._currentUserId,
                    text, DateTimeOffset.UtcNow, "Visible");
                owner._chatMessages.Add(message);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json")
                });
            }

            if (request.RequestUri?.AbsolutePath.EndsWith("/media-permissions", StringComparison.Ordinal) == true
                || request.RequestUri?.AbsolutePath.EndsWith("/microphone-permission", StringComparison.Ordinal) == true
                || request.RequestUri?.AbsolutePath.EndsWith("/screen-share-permission", StringComparison.Ordinal) == true
                || request.RequestUri?.AbsolutePath.EndsWith("/whiteboard-permission", StringComparison.Ordinal) == true
                || request.RequestUri?.AbsolutePath.EndsWith("/file-share-permission", StringComparison.Ordinal) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            var response = new HttpResponseMessage(owner._joinStatus);
            if (request.RequestUri?.AbsolutePath.EndsWith("/mute-all", StringComparison.Ordinal) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            if (owner._joinStatus == HttpStatusCode.OK)
            {
                response.Content = new StringContent(
                    $$"""{"serverUrl":"wss://media.test","token":"t","room":"r","role":"{{owner._joinRole}}","expiresAtUtc":"2030-01-01T00:00:00Z","presenterIdentity":"u-host","iceServers":[{"urls":["turn:t.test:3478"],"username":"u","credential":"c"}],"canManageRoom":{{(owner._joinCanManageRoom ?? (owner._joinRole == "Host") ? "true" : "false")}}}""",
                    Encoding.UTF8,
                    "application/json");
            }

            return Task.FromResult(response);
        }
    }

    private BunitJSModuleInterop SetupModule(string previewResult = "ok", string connectResult = "ok")
    {
        var module = JSInterop.SetupModule("./ksc-room.js?v=room-permission-ack-6");
        module.Setup<bool>("isSupported").SetResult(true);
        module.Setup<string>("startPreview", _ => true).SetResult(previewResult);
        module.Setup<string>("connect", _ => true).SetResult(connectResult);
        module.SetupVoid("disconnect").SetVoidResult();
        module.SetupVoid("stopPreview").SetVoidResult();
        module.SetupVoid("setVideoQualityMode", _ => true).SetVoidResult();
        module.SetupVoid("setRoomWindowState", invocation => invocation.Arguments.Count == 2).SetVoidResult();
        module.SetupVoid("initializeRoomWindows", _ => true).SetVoidResult();
        module.Setup<bool>("restoreRoomWindow", _ => true).SetResult(true);
        module.Setup<bool>("isMicEnabled").SetResult(true);
        module.Setup<Room.RoomParticipant[]>("currentParticipants").SetResult([]);
        module.Setup<bool>("announceMuteAll").SetResult(true);
        module.Setup<bool>("requestPermission", _ => true).SetResult(true);
        module.Setup<bool>("decidePermission", _ => true).SetResult(true);
        return module;
    }

    private static void OpenRoomControls(IRenderedComponent<Room> cut)
    {
        if (cut.FindAll(".ksc-room-controls-content").Count == 0)
        {
            cut.Find(".ksc-room-menu-toggle").Click();
        }
    }

    [Fact]
    public void The_lobby_shows_the_self_view_and_the_join_button_and_opens_the_devices()
    {
        var module = SetupModule();

        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));

        cut.WaitForAssertion(() => module.VerifyInvoke("startPreview"));
        Assert.NotEmpty(cut.FindAll("video.ksc-preview"));
        Assert.Contains("بررسی برنامهٔ فصل آینده", cut.Find(".ksc-room-lobby-copy").TextContent, StringComparison.Ordinal);
        Assert.Contains("مرور اولویت‌ها و تصمیم‌های باز", cut.Find(".ksc-room-lobby-copy").TextContent, StringComparison.Ordinal);
        Assert.Contains("آنلاین", cut.Find(".ksc-room-meeting-details").TextContent, StringComparison.Ordinal);
        Assert.Contains("شمارهٔ جلسه", cut.Find(".ksc-room-meeting-details").TextContent, StringComparison.Ordinal);
        Assert.Contains(cut.FindAll("button"), b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("[role=alert]"));
    }

    [Theory]
    [InlineData("NotAllowedError", "مسدود")]
    [InlineData("NotFoundError", "پیدا نشد")]
    [InlineData("NotReadableError", "برنامهٔ دیگری")]
    public void A_device_problem_is_explained_in_plain_persian_and_does_not_block_joining(string code, string expected)
    {
        SetupModule(previewResult: code);

        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));

        cut.WaitForAssertion(() => Assert.Contains(expected, cut.Find("[role=alert]").TextContent, StringComparison.Ordinal));
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal) && b.HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "باز نیست")]
    [InlineData(HttpStatusCode.Forbidden, "اجازه")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "حضوری")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "در دسترس نیست")]
    public void A_refused_join_shows_the_reason_and_stays_in_the_lobby(HttpStatusCode status, string expected)
    {
        SetupModule();
        _joinStatus = status;
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));

        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.Contains(expected, cut.Find("[role=status]").TextContent, StringComparison.Ordinal));
        Assert.Equal(1, _joinCalls);
        Assert.NotEmpty(cut.FindAll("video.ksc-preview"));
    }

    [Fact]
    public void A_granted_join_connects_with_the_token_and_relay_servers_and_shows_the_controls()
    {
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));

        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);
        var connect = module.Invocations.Single(i => i.Identifier == "connect");
        Assert.Equal("wss://media.test", connect.Arguments[0]);
        Assert.Equal("t", connect.Arguments[1]);
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "initializeRoomWindows");
        Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("aria-label") == "خروج از جلسه");
        Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("aria-label") == "بی‌صدا کردن همهٔ شرکت‌کنندگان");
    }

    [Fact]
    public void Lobby_renders_meeting_description_as_safe_rich_text()
    {
        _meetingDescription = "<p>تست <strong>۳</strong></p>";
        SetupModule();

        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));

        var description = cut.Find(".ksc-room-meeting-description");
        Assert.Equal("تست ۳", description.TextContent.Trim());
        Assert.Single(description.QuerySelectorAll("strong"));
    }

    [Fact]
    public void The_room_chat_loads_and_sends_messages_as_plain_text()
    {
        var module = SetupModule();
        _chatMessages.Add(new RoomChatMessageDto(Guid.NewGuid(), 1, Guid.NewGuid(), "پیام قبلی", DateTimeOffset.UtcNow, "Visible"));
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(button => button.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.Find(".ksc-room-window-dock-toggle").Click();
        var dockChatButton = cut.FindAll(".ksc-room-window-dock-menu button").Single(button => button.TextContent.Contains("گفت‌وگو", StringComparison.Ordinal));
        Assert.Equal("گفت‌وگو", dockChatButton.TextContent.Trim());

        cut.Find("button[aria-label='گفت‌وگوی جلسه']").Click();
        cut.WaitForAssertion(() => Assert.Contains("پیام قبلی", cut.Find("[role=log]").TextContent, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll(".ksc-room-chat.ksc-window-hidden"));

        cut.Find("textarea[aria-label='پیام شما']").Input("<script>alert(1)</script>");
        cut.Find("form.ksc-room-chat-compose").Submit();

        cut.WaitForAssertion(() => Assert.Contains("<script>alert(1)</script>", cut.Find("[role=log]").TextContent, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("[role=log] script"));
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "connect");
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "scrollChatToBottom");
    }

    [Fact]
    public void Guests_do_not_get_the_member_chat_control()
    {
        _joinRole = "Guest";
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(button => button.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        Assert.Empty(cut.FindAll("button[aria-label='گفت‌وگوی جلسه']"));
    }

    [Fact]
    public async Task The_room_chat_api_client_uses_the_meeting_scoped_endpoints()
    {
        var factory = new CapturingFactory();
        factory.Handler.Response = new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(JsonSerializer.Serialize(new RoomChatMessageDto(
                Guid.NewGuid(), 1, Guid.NewGuid(), "سلام", DateTimeOffset.UtcNow, "Visible")), Encoding.UTF8, "application/json")
        };
        var client = new RoomApiClient(factory);

        var (message, error) = await client.SendChatMessageAsync(MeetingId, "سلام", CancellationToken.None);

        Assert.Null(error);
        Assert.Equal("سلام", message?.Text);
        Assert.EndsWith($"/api/v1/meetings/{MeetingId}/chat", factory.Handler.LastRequest!.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Post, factory.Handler.LastRequest.Method);
    }

    [Fact]
    public async Task The_room_chat_api_client_reports_authorization_and_room_closed_errors()
    {
        var factory = new CapturingFactory();
        var client = new RoomApiClient(factory);
        factory.Handler.Response = new HttpResponseMessage(HttpStatusCode.Forbidden);

        var (messages, listError) = await client.ListChatMessagesAsync(MeetingId, 0, CancellationToken.None);
        Assert.Empty(messages);
        Assert.Contains("اجازه", listError, StringComparison.Ordinal);

        factory.Handler.Response = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
        var (message, sendError) = await client.SendChatMessageAsync(MeetingId, "سلام", CancellationToken.None);
        Assert.Null(message);
        Assert.Contains("امکان‌پذیر نیست", sendError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("auto", "خودکار")]
    [InlineData("1080", "1080p")]
    [InlineData("720", "720p")]
    [InlineData("480", "480p")]
    public void The_custom_camera_quality_menu_shows_modes_and_applies_the_selected_mode(string mode, string label)
    {
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.Find("button.ksc-room-quality-picker").Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".ksc-room-quality-menu")));
        var option = cut.FindAll(".ksc-room-quality-menu button[role='menuitemradio']")
            .Single(button => button.TextContent.Contains(label, StringComparison.Ordinal));
        option.Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ksc-room-quality-menu")));
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "setVideoQualityMode"
            && invocation.Arguments[0]?.ToString() == mode);
    }

    [Fact]
    public void Quality_controls_remain_available_with_multiple_active_camera_participants()
    {
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);
        cut.InvokeAsync(() => cut.Instance.OnParticipants(
        [
            new Room.RoomParticipant("local", "من", true, true),
            new Room.RoomParticipant("remote-1", "شرکت‌کنندهٔ اول", false, true),
            new Room.RoomParticipant("remote-2", "شرکت‌کنندهٔ دوم", false, true),
            new Room.RoomParticipant("remote-3", "شرکت‌کنندهٔ سوم", false, true),
        ]));
        cut.Find(".ksc-room-roster-toggle").Click();

        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".ksc-room-roster-list > li").Count));
        cut.Find("button.ksc-room-quality-picker").Click();
        cut.FindAll(".ksc-room-quality-menu button[role='menuitemradio']")
            .Single(button => button.TextContent.Contains("1080p", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ksc-room-quality-menu")));
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "setVideoQualityMode");
        Assert.Contains(cut.FindAll(".ksc-room-roster-list > li"), item => item.TextContent.Contains("شرکت‌کنندهٔ سوم", StringComparison.Ordinal));
    }

    [Fact]
    public void Quality_details_can_be_dismissed_without_reopening_the_quality_button()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.Find("button.ksc-room-quality-info").Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".ksc-room-quality-details")));
        cut.Find(".ksc-room-quality-details-heading button").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ksc-room-quality-details")));
    }

    [Fact]
    public void Quality_menu_can_be_dismissed_by_clicking_outside_it()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.Find("button.ksc-room-quality-picker").Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".ksc-room-quality-menu")));
        cut.Find("button.ksc-room-quality-dismiss").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ksc-room-quality-menu")));
    }

    [Fact]
    public void Quality_menu_can_be_dismissed_with_escape()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        var qualityControls = cut.Find(".ksc-room-quality-controls");
        cut.Find("button.ksc-room-quality-picker").Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".ksc-room-quality-menu")));
        qualityControls.KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ksc-room-quality-menu")));
    }

    [Fact]
    public void Only_the_meeting_presenter_sees_the_mute_all_control()
    {
        _joinRole = "Participant";
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        Assert.DoesNotContain(cut.FindAll("button"), b => b.GetAttribute("title") == "بی‌صدا کردن همهٔ شرکت‌کنندگان");
        Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("title") == "ضبط برای من");
        Assert.DoesNotContain(cut.FindAll("button"), b => b.GetAttribute("title") == "ضبط سروری جلسه");
    }

    [Fact]
    public void A_participant_can_start_a_private_local_recording_without_server_recording_access()
    {
        var module = SetupModule();
        module.Setup<string>("startLocalRecording", _ => true).SetResult("started-audio");
        JSInterop.Setup<bool>("confirm", _ => true).SetResult(true);
        _joinRole = "Participant";
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.Find("button[title='ضبط برای من']").Click();

        cut.WaitForAssertion(() => Assert.Contains("ذخیره روی دستگاه شما", cut.Markup, StringComparison.Ordinal));
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "startLocalRecording");
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier == "SetRecordingAsync");
    }

    [Fact]
    public void A_muted_participant_is_shown_with_a_slash_over_the_microphone_icon()
    {
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);
        cut.InvokeAsync(() => cut.Instance.OnParticipants(
        [
            new Room.RoomParticipant("u-host", "برگزارکننده", true, true),
            new Room.RoomParticipant("u-member", "شرکت‌کننده", false, false),
        ]));
        cut.Find(".ksc-room-roster-toggle").Click();

        cut.WaitForAssertion(() => Assert.Contains("ksc-mic-off-icon", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("aria-label=\"میکروفون بی‌صدا\"", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_room_microphone_control_and_local_participant_status_stay_in_sync()
    {
        _joinRole = "Participant";
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(button => button.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.InvokeAsync(() => cut.Instance.OnParticipants(
        [
            new Room.RoomParticipant("u-member", "شرکت‌کننده", true, false),
            new Room.RoomParticipant("u-host", "برگزارکننده", false, false),
        ]));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("off", cut.Find("button[aria-label='میکروفون']").GetAttribute("data-microphone-state"));
            Assert.Contains("ksc-room-mic-state off", cut.Find("li").OuterHtml, StringComparison.Ordinal);
        });

        cut.InvokeAsync(() => cut.Instance.OnParticipants(
        [
            new Room.RoomParticipant("u-member", "شرکت‌کننده", true, true),
            new Room.RoomParticipant("u-host", "برگزارکننده", false, false),
        ]));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("on", cut.Find("button[aria-label='میکروفون']").GetAttribute("data-microphone-state"));
            Assert.Contains("ksc-room-mic-state on", cut.Find("li").OuterHtml, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_mute_all_notice_never_marks_the_presenter_muted()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(button => button.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.InvokeAsync(() => cut.Instance.OnMuteAllNotice());

        var microphone = cut.Find("button[aria-label='میکروفون']");
        Assert.DoesNotContain("disabled", microphone.OuterHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("بی‌صدا شدند. برای صحبت", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_participant_is_notified_and_can_request_permission_to_speak()
    {
        _joinRole = "Participant";
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.InvokeAsync(() => cut.Instance.OnMuteAllNotice());

        cut.WaitForAssertion(() => Assert.Contains("برگزارکننده میکروفن‌ها را بی‌صدا کرده است", cut.Markup, StringComparison.Ordinal));
        cut.Find("button[title='درخواست صحبت']").Click();

        Assert.Contains("درخواست صحبت", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(JSInterop.Invocations, invocation => invocation.Identifier == "requestPermission" && Equals(invocation.Arguments[0], "speak"));

        cut.InvokeAsync(() => cut.Instance.OnPermissionRequestDeliveryFailed("speak"));

        cut.WaitForAssertion(() => Assert.Contains("درخواست صحبت", cut.Find("button[aria-label='درخواست صحبت']").GetAttribute("title"), StringComparison.Ordinal));

        cut.Find("button[title='درخواست صحبت']").Click();
        Assert.Equal(2, JSInterop.Invocations.Count(invocation => invocation.Identifier == "requestPermission" && Equals(invocation.Arguments[0], "speak")));

        cut.InvokeAsync(() => cut.Instance.OnPermissionRequestDeliveryAcknowledged("speak"));

        cut.InvokeAsync(() => cut.Instance.OnParticipants(
        [
            new Room.RoomParticipant("u-member", "شرکت‌کننده", true, false),
        ]));
        cut.Find(".ksc-room-roster-toggle").Click();
        cut.WaitForAssertion(() => Assert.Contains("ksc-raised-hand", cut.Markup, StringComparison.Ordinal));

        cut.InvokeAsync(() => cut.Instance.OnSpeakDecision(true));

        cut.WaitForAssertion(() => Assert.Contains("درخواست شما تأیید شد", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("disabled", cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "میکروفون").OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void The_presenter_can_approve_a_participants_speak_request()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.InvokeAsync(() => cut.Instance.OnPermissionRequest("u-member", "شرکت‌کننده", "speak"));

        Assert.Contains("شرکت‌کننده", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("درخواست دسترسی جدید", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("ksc-window-hidden", cut.Find(".ksc-room-roster").GetAttribute("class"), StringComparison.Ordinal);
        Assert.DoesNotContain(cut.FindAll(".ksc-room-tools-controls .ksc-permission-requests"), _ => true);
        Assert.Contains("ksc-room-request-card", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".ksc-room-bar .ksc-room-request-list, .ksc-room-bar .ksc-room-request-card"));
        Assert.NotNull(cut.Find(".ksc-room-request-list").Closest(".ksc-room-roster"));
        var allow = cut.Find("button[aria-label='تأیید درخواست صحبت برای شرکت‌کننده']");
        allow.Click();

        cut.WaitForAssertion(() => Assert.Contains(JSInterop.Invocations, invocation => invocation.Identifier == "decidePermission"
            && Equals(invocation.Arguments[0], "u-member") && Equals(invocation.Arguments[1], "speak") && Equals(invocation.Arguments[2], true)));
    }

    [Fact]
    public void A_room_manager_can_grant_permissions_to_a_participant_without_a_pending_request()
    {
        _joinCanManageRoom = true;
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(button => button.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);
        cut.InvokeAsync(() => cut.Instance.OnParticipants(
        [
            new Room.RoomParticipant("u-member", "شرکت‌کننده", false, false),
            new Room.RoomParticipant("u-host", "دبیر جلسه", true, true),
        ]));
        cut.Find(".ksc-room-roster-toggle").Click();

        cut.WaitForAssertion(() => Assert.Contains("مجوزها", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("برای اعطای مجوز بدون درخواست", cut.Markup, StringComparison.Ordinal);
        var grantAll = cut.Find("button[aria-label='اعطای همهٔ دسترسی‌ها به شرکت‌کننده']");
        Assert.NotNull(grantAll);
        grantAll.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(4, module.Invocations.Count(invocation => invocation.Identifier == "decidePermission"
                && Equals(invocation.Arguments[0], "u-member") && Equals(invocation.Arguments[2], true)));
            Assert.Contains(module.Invocations, invocation => invocation.Identifier == "decidePermission"
                && Equals(invocation.Arguments[0], "u-member") && Equals(invocation.Arguments[1], "speak") && Equals(invocation.Arguments[2], true));
            Assert.Contains(module.Invocations, invocation => invocation.Identifier == "decidePermission"
                && Equals(invocation.Arguments[0], "u-member") && Equals(invocation.Arguments[1], "screen-share") && Equals(invocation.Arguments[2], true));
            Assert.Contains(module.Invocations, invocation => invocation.Identifier == "decidePermission"
                && Equals(invocation.Arguments[0], "u-member") && Equals(invocation.Arguments[1], "whiteboard") && Equals(invocation.Arguments[2], true));
            Assert.Contains(module.Invocations, invocation => invocation.Identifier == "decidePermission"
                && Equals(invocation.Arguments[0], "u-member") && Equals(invocation.Arguments[1], "file-share") && Equals(invocation.Arguments[2], true));
        });
    }

    [Fact]
    public void The_presenter_can_see_and_decide_requests_even_when_room_management_flag_is_false()
    {
        _joinCanManageRoom = false;
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.InvokeAsync(() => cut.Instance.OnPermissionRequest("u-member", "شرکت‌کننده", "speak"));

        cut.WaitForAssertion(() => Assert.Contains("ksc-room-request-card", cut.Markup, StringComparison.Ordinal));
        var allow = cut.Find("button[aria-label='تأیید درخواست صحبت برای شرکت‌کننده']");
        allow.Click();

        cut.WaitForAssertion(() => Assert.Contains(JSInterop.Invocations, invocation => invocation.Identifier == "decidePermission"
            && Equals(invocation.Arguments[0], "u-member") && Equals(invocation.Arguments[1], "speak") && Equals(invocation.Arguments[2], true)));
    }

    [Fact]
    public void If_the_media_connection_fails_the_user_returns_to_the_lobby_with_a_message()
    {
        SetupModule(connectResult: "boom");
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));

        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.Contains("برقرار نشد", cut.Find("[role=status]").TextContent, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("[role=toolbar]"));
    }

    [Fact]
    public void A_final_disconnect_can_rejoin_with_a_fresh_room_token()
    {
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));

        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));

        cut.InvokeAsync(() => cut.Instance.OnRoomState("disconnected"));

        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("button"), b => b.TextContent.Contains("اتصال دوباره", StringComparison.Ordinal)));
        cut.FindAll("button").First(b => b.TextContent.Contains("اتصال دوباره", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        Assert.Equal(2, _joinCalls);
        Assert.Equal(2, module.Invocations.Count(i => i.Identifier == "connect"));
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Contains("اتصال دوباره", StringComparison.Ordinal));
    }

    [Fact]
    public void Leaving_intentionally_does_not_offer_reconnect()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));

        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);
        cut.Find("button[title='خروج از جلسه']").Click();

        cut.WaitForAssertion(() => Assert.Contains("از جلسه خارج شدید", cut.Find("[role=status]").TextContent, StringComparison.Ordinal));
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Contains("اتصال دوباره", StringComparison.Ordinal));
        Assert.Contains(cut.FindAll("a"), link => link.GetAttribute("href") == "/"
            && link.TextContent.Contains("بازگشت به صفحهٔ اصلی", StringComparison.Ordinal));
        Assert.Contains(cut.FindAll("button"), button => button.TextContent.Contains("آماده‌سازی برای ورود دوباره", StringComparison.Ordinal));
    }

    [Fact]
    public void The_participant_roster_shows_local_and_remote_names()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);
        cut.Find(".ksc-room-roster-toggle").Click();

        cut.InvokeAsync(() => cut.Instance.OnParticipants(
        [
            new Room.RoomParticipant("local-user", "سارا", true, true),
            new Room.RoomParticipant("remote-user", "رضا", false, false)
        ]));

        cut.WaitForAssertion(() =>
        {
            var roster = cut.Find("[aria-label='شرکت‌کنندگان جلسه']");
            Assert.Contains("سارا", roster.TextContent, StringComparison.Ordinal);
            Assert.Contains("رضا", roster.TextContent, StringComparison.Ordinal);
            Assert.Contains("سارا", roster.TextContent, StringComparison.Ordinal);
            Assert.Contains("میکروفون روشن", roster.TextContent, StringComparison.Ordinal);
            Assert.Contains("بی‌صدا", roster.TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void The_participant_list_can_be_collapsed_and_reopened_from_the_room_toolbar()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);
        cut.InvokeAsync(() => cut.Instance.OnParticipants([new Room.RoomParticipant("local-user", "سارا", true, true)]));
        cut.Find(".ksc-room-roster-toggle").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ksc-room-roster.ksc-window-hidden")));

        cut.Find(".ksc-room-roster-toggle").Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".ksc-room-roster.ksc-window-hidden")));

        cut.Find(".ksc-room-roster-toggle").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ksc-room-roster.ksc-window-hidden")));
    }

    [Fact]
    public void Participant_and_chat_windows_close_from_their_titlebar_buttons()
    {
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(button => button.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".ksc-room-window-dock")));
        OpenRoomControls(cut);

        cut.Find(".ksc-room-window-dock-toggle").Click();
        cut.FindAll(".ksc-room-window-dock-menu button").Single(button => button.TextContent.Contains("شرکت‌کنندگان", StringComparison.Ordinal)).Click();
        cut.FindAll(".ksc-room-window-dock-menu button").Single(button => button.TextContent.Contains("گفت‌وگو", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".ksc-room-roster.ksc-window-hidden"));
            Assert.Empty(cut.FindAll(".ksc-room-chat.ksc-window-hidden"));
        });

        cut.Find(".ksc-room-roster button[aria-label='بستن پنجره']").Click();
        cut.Find(".ksc-room-chat button[aria-label='بستن گفت‌وگو']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Single(cut.FindAll(".ksc-room-roster.ksc-window-hidden"));
            Assert.Single(cut.FindAll(".ksc-room-chat.ksc-window-hidden"));
        });

        cut.FindAll(".ksc-room-window-dock-menu button").Single(button => button.TextContent.Contains("شرکت‌کنندگان", StringComparison.Ordinal)).Click();
        cut.FindAll(".ksc-room-window-dock-menu button").Single(button => button.TextContent.Contains("گفت‌وگو", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".ksc-room-roster.ksc-window-hidden"));
            Assert.Empty(cut.FindAll(".ksc-room-chat.ksc-window-hidden"));
        });
        var restoredWindows = module.Invocations
            .Where(invocation => invocation.Identifier == "restoreRoomWindow")
            .Select(invocation => invocation.Arguments[0] as string)
            .TakeLast(2);
        Assert.Equal(["participants", "chat"], restoredWindows);

        cut.Find(".ksc-room-chat button[aria-label='کوچک‌کردن پنجره']").Click();
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "setRoomWindowState"
            && invocation.Arguments[0] as string == "chat"
            && invocation.Arguments[1] as string == "minimize");
    }

    [Fact]
    public void Browser_stopping_screen_share_updates_the_control_state()
    {
        SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));
        cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=toolbar]")));
        OpenRoomControls(cut);

        cut.InvokeAsync(() => cut.Instance.OnScreenShare(true));
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("title") == "توقف اشتراک صفحه"));

        cut.InvokeAsync(() => cut.Instance.OnScreenShare(false));
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("title") == "اشتراک صفحه"));
    }

    [Fact]
    public async Task The_mute_all_client_calls_the_manager_endpoint()
    {
        var factory = new CapturingFactory();
        var client = new RoomApiClient(factory);

        var error = await client.MuteAllAsync(MeetingId, CancellationToken.None);

        Assert.Null(error);
        Assert.EndsWith($"/api/v1/meetings/{MeetingId}/room/mute-all", factory.Handler.LastRequest!.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Post, factory.Handler.LastRequest.Method);
    }

    [Fact]
    public async Task Recording_client_displays_the_api_problem_detail_for_unavailable_recording()
    {
        var factory = new CapturingFactory();
        factory.Handler.Response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { detail = "Recording path is not configured." }), Encoding.UTF8, "application/problem+json"),
        };
        var client = new RoomApiClient(factory);

        var error = await client.SetRecordingAsync(MeetingId, true, CancellationToken.None);

        Assert.Equal("Recording path is not configured.", error);
    }

    private sealed class CapturingFactory : IHttpClientFactory
    {
        public CapturingHandler Handler { get; } = new();

        public HttpClient CreateClient(string name) => new(Handler) { BaseAddress = new Uri("https://api.example.test/") };
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public HttpResponseMessage Response { get; set; } = new(HttpStatusCode.NoContent);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(Response);
        }
    }

    [Fact]
    public void Preview_requests_only_the_devices_enabled_by_the_user()
    {
        var module = SetupModule();
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.Contains(module.Invocations, i => i.Identifier == "startPreview"));
        Assert.Equal((true, true), LastPreviewRequest(module));

        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "میکروفون").Click();
        cut.WaitForAssertion(() => Assert.Equal((true, false), LastPreviewRequest(module)));

        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "دوربین").Click();
        cut.WaitForAssertion(() => Assert.Contains(module.Invocations, i => i.Identifier == "stopPreview"));
        Assert.Equal((true, false), LastPreviewRequest(module));
    }

    [Fact]
    public void Denying_preview_permission_does_not_block_joining_without_devices()
    {
        var module = SetupModule(previewResult: "NotAllowedError");
        var cut = Render<Room>(p => p.Add(c => c.MeetingId, MeetingId));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("video.ksc-preview")));

        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "میکروفون").Click();
        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "دوربین").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[role=alert]")));
        var join = cut.FindAll("button").First(b => b.TextContent.Contains("ورود به جلسه", StringComparison.Ordinal));
        Assert.False(join.HasAttribute("disabled"));
        join.Click();
        cut.WaitForAssertion(() => Assert.Contains(module.Invocations, i => i.Identifier == "connect"));
        var connect = module.Invocations.Last(i => i.Identifier == "connect");
        Assert.Equal(false, connect.Arguments[7]);
        Assert.Equal("u-host", connect.Arguments[8]);
        Assert.Equal(true, connect.Arguments[9]);
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "initializeRoomWindows");
    }

    private static (bool Video, bool Audio) LastPreviewRequest(BunitJSModuleInterop module)
    {
        var args = module.Invocations.Last(i => i.Identifier == "startPreview").Arguments;
        return ((bool)args[1]!, (bool)args[2]!);
    }
}
