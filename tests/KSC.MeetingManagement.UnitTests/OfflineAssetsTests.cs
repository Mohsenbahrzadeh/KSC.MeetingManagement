using System.Text.RegularExpressions;

namespace KSC.MeetingManagement.UnitTests;

/// <summary>The web app must work without internet: the Persian font ships with it and no style or script points to another host.</summary>
public class OfflineAssetsTests
{
    private static string WebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && dir.GetFiles("KSC.MeetingManagement.sln").Length == 0)
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "src", "KSC.MeetingManagement.Web");
    }

    [Fact]
    public void The_persian_font_is_bundled_with_its_licence_and_declared_locally()
    {
        var root = WebRoot();
        var css = File.ReadAllText(Path.Combine(root, "wwwroot", "app.css"));

        Assert.True(new FileInfo(Path.Combine(root, "wwwroot", "fonts", "Vazirmatn-Variable.woff2")).Length > 50_000);
        Assert.True(File.Exists(Path.Combine(root, "wwwroot", "fonts", "OFL.txt")));
        Assert.Contains("@font-face", css, StringComparison.Ordinal);
        Assert.Contains("fonts/Vazirmatn-Variable.woff2", css, StringComparison.Ordinal);
    }

    [Fact]
    public void Meeting_room_mobile_controls_use_a_bounded_touch_grid()
    {
        var css = File.ReadAllText(Path.Combine(WebRoot(), "wwwroot", "app.css"));
        var mobileLayout = css[css.LastIndexOf("/* Final room mobile layout", StringComparison.Ordinal)..];

        Assert.Contains("@media (max-width: 760px)", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("grid-template-columns: repeat(4, 2.75rem) !important", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("justify-content: center;", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("column-gap: .2rem !important", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("grid-column: 3;", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("max-block-size: min(48dvh, 24rem)", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("overflow-y: auto", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("grid-auto-flow: row", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("grid-auto-rows: minmax(2.9rem, auto)", mobileLayout, StringComparison.Ordinal);
        Assert.Contains(".ksc-room-bar.ksc-room-bar-open .ksc-room-chat-control", mobileLayout, StringComparison.Ordinal);
        Assert.Contains(".ksc-room-bar.ksc-room-bar-open .ksc-room-file-share-button", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("env(safe-area-inset-left)", mobileLayout, StringComparison.Ordinal);
        Assert.Contains("@media (max-width: 380px)", mobileLayout, StringComparison.Ordinal);
        Assert.Contains(".ksc-room-page .ksc-room-window { min-inline-size: 0; max-inline-size: calc(100vw - .75rem); max-block-size: calc(100dvh - 1rem); resize: both; }", css, StringComparison.Ordinal);
        Assert.Contains("Last-mile room fixes: keep the lobby scrollable and the in-call UI inside a phone viewport.", css, StringComparison.Ordinal);
        Assert.Contains(".ksc-room-page .ksc-room-bar.ksc-room-bar-open .ksc-room-controls-content {", css, StringComparison.Ordinal);
        Assert.Contains(".ksc-room-window-resize-corner { position: absolute; right: 0;", css, StringComparison.Ordinal);
        Assert.DoesNotContain(".ksc-room-window-resize-corner { position: absolute; inset-inline-end: 0;", css, StringComparison.Ordinal);
        Assert.Contains("--ksc-mobile-controls-clearance", css, StringComparison.Ordinal);
        Assert.Contains("block-size: max(0px, calc(100dvh - 3.5rem - var(--ksc-mobile-controls-clearance, 0px)))", css, StringComparison.Ordinal);
        Assert.Contains("height: () => window.matchMedia(\"(max-width: 760px)\").matches ? Math.min(window.innerHeight * .66, 560) : window.innerHeight * .76", File.ReadAllText(Path.Combine(WebRoot(), "wwwroot", "ksc-room.js")), StringComparison.Ordinal);
    }

    [Fact]
    public void No_stylesheet_script_or_font_is_loaded_from_another_host()
    {
        var root = WebRoot();
        var files = Directory.GetFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".css", StringComparison.Ordinal) || f.EndsWith(".html", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        var external = new Regex(@"(src|href)\s*=\s*""https?://|url\(\s*['""]?https?://|@import\s+(url\()?['""]?https?://", RegexOptions.IgnoreCase);

        var offenders = files.Where(f => external.IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ToList();

        Assert.NotEmpty(files);
        Assert.Empty(offenders);
    }

    [Fact]
    public void The_meeting_room_library_is_bundled_with_its_licence_and_loaded_only_from_this_site()
    {
        var wwwroot = Path.Combine(WebRoot(), "wwwroot");
        var script = File.ReadAllText(Path.Combine(wwwroot, "ksc-room.js"));

        Assert.True(new FileInfo(Path.Combine(wwwroot, "lib", "livekit-client", "livekit-client.esm.mjs")).Length > 500_000);
        Assert.True(File.Exists(Path.Combine(wwwroot, "lib", "livekit-client", "LICENSE.txt")));
        Assert.Contains("./lib/livekit-client/livekit-client.esm.mjs", script, StringComparison.Ordinal);
        Assert.Contains("adaptiveStream: true", script, StringComparison.Ordinal);
        Assert.Contains("dynacast: true", script, StringComparison.Ordinal);
        Assert.Contains("function isParticipantMicrophoneEnabled(participant)", script, StringComparison.Ordinal);
        Assert.Contains("isMicrophoneEnabled: isParticipantMicrophoneEnabled(participant)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("participant.isMicrophoneEnabled\n            ||", script, StringComparison.Ordinal);
        Assert.Contains("ScreenSharePresets.h1080fps15.encoding", script, StringComparison.Ordinal);
        Assert.Contains("ScreenSharePresets.h720fps15, ScreenSharePresets.h360fps15", script, StringComparison.Ordinal);
        Assert.Contains("contentHint: \"detail\"", script, StringComparison.Ordinal);
        Assert.Contains("video.videoWidth && video.videoHeight", script, StringComparison.Ordinal);
        Assert.Contains("videoSimulcastLayers: [VideoPresets.h360, VideoPresets.h720]", script, StringComparison.Ordinal);
        Assert.Contains("room?.localParticipant?.videoTrackPublications", script, StringComparison.Ordinal);
        Assert.Contains("publication.source === Track.Source.Camera", script, StringComparison.Ordinal);
        Assert.Contains("Quality controls apply only to this browser's published camera tracks", script, StringComparison.Ordinal);
        Assert.Contains("RoomEvent.DataReceived", script, StringComparison.Ordinal);
        Assert.Contains("ksc-whiteboard-v1", script, StringComparison.Ordinal);
        Assert.Contains("sendWhiteboardSnapshot(participant.identity)", script, StringComparison.Ordinal);
        Assert.Contains("type: \"stroke-append\"", script, StringComparison.Ordinal);
        Assert.Contains("type: \"item\"", script, StringComparison.Ordinal);
        Assert.Contains("whiteboardPolygonVertices(item)", script, StringComparison.Ordinal);
        Assert.Contains("\"pentagon\", \"hexagon\", \"star\"", script, StringComparison.Ordinal);
        Assert.Contains("whiteboardTool === \"select\"", script, StringComparison.Ordinal);
        Assert.Contains("whiteboardTool === \"eraser\"", script, StringComparison.Ordinal);
        Assert.Contains("function drawWhiteboardIcon", script, StringComparison.Ordinal);
        Assert.Contains("function restoreRoomWindowGeometry", script, StringComparison.Ordinal);
        Assert.Contains("function updateRoomWindowMaximizeButton", script, StringComparison.Ordinal);
        Assert.Contains("element.classList.remove(\"is-maximized\");", script, StringComparison.Ordinal);
        Assert.Contains("restoreRoomWindowGeometry(element);", script, StringComparison.Ordinal);
        Assert.Contains("button.textContent = maximized ? \"❐\" : \"□\"", script, StringComparison.Ordinal);
        Assert.Contains("restoreRect: element.dataset.restoreRect", script, StringComparison.Ordinal);
        Assert.Contains("const preserveGeometry = minimized || maximized", script, StringComparison.Ordinal);
        Assert.Contains("data-room-window-action", script, StringComparison.Ordinal);
        Assert.Contains("kind === \"sticky\"", script, StringComparison.Ordinal);
        Assert.Contains("setWhiteboardFillEnabled", script, StringComparison.Ordinal);
        Assert.Contains("translateWhiteboardItem", script, StringComparison.Ordinal);
        Assert.Contains("export async function redoWhiteboard", script, StringComparison.Ordinal);
        Assert.Contains("export function setWhiteboardStrokeWidth", script, StringComparison.Ordinal);
        Assert.Contains("export function exportWhiteboard", script, StringComparison.Ordinal);
        Assert.Contains("export async function deleteWhiteboardSelection", script, StringComparison.Ordinal);
        Assert.Contains("whiteboardSelection = new Set", script, StringComparison.Ordinal);
        Assert.Contains("whiteboardMarquee", script, StringComparison.Ordinal);
        Assert.Contains("function getWhiteboardResizeHandle", script, StringComparison.Ordinal);
        Assert.Contains("function resizeWhiteboardSelection", script, StringComparison.Ordinal);
        Assert.Contains("if (window.matchMedia(\"(max-width: 760px)\").matches)", script, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener(\"pointermove\", resizeMove)", script, StringComparison.Ordinal);
        Assert.Contains("const resizeCornerOnLeft = event.clientX < rect.left + rect.width / 2", script, StringComparison.Ordinal);
        Assert.Contains("function consumeWhiteboardTool", script, StringComparison.Ordinal);
        Assert.Contains("document.addEventListener(\"keydown\", whiteboardKeyHandler)", script, StringComparison.Ordinal);
        Assert.Contains("type: \"delete-items\"", script, StringComparison.Ordinal);
        Assert.Contains("type: \"redo-delete\"", script, StringComparison.Ordinal);
        Assert.Contains("whiteboardDrag.items", script, StringComparison.Ordinal);
        Assert.Contains("function whiteboardItemBounds", script, StringComparison.Ordinal);
        Assert.Contains("distanceToSegment", script, StringComparison.Ordinal);
        Assert.Contains("export async function startLocalRecording", script, StringComparison.Ordinal);
        Assert.Contains("export async function stopLocalRecording", script, StringComparison.Ordinal);
        Assert.Contains("new MediaRecorder", script, StringComparison.Ordinal);
        Assert.Contains("30 * 60 * 1000", script, StringComparison.Ordinal);
        Assert.Contains("downloadRecordingPart", script, StringComparison.Ordinal);
        Assert.Contains("getDisplayMedia", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ksc-screen-share-on-board", script, StringComparison.Ordinal);
        Assert.DoesNotContain("whiteboardCanvas.parentElement.appendChild(tile)", script, StringComparison.Ordinal);
        Assert.Contains("permission-request", script, StringComparison.Ordinal);
        Assert.Contains("permission-decision", script, StringComparison.Ordinal);
        Assert.Contains("export async function requestPermission", script, StringComparison.Ordinal);
        Assert.Contains("Broadcast requests to the room instead of targeting a cached manager list", script, StringComparison.Ordinal);
        Assert.Contains("const requestId = crypto.randomUUID()", script, StringComparison.Ordinal);
        Assert.Contains("permission-request-ack", script, StringComparison.Ordinal);
        Assert.Contains("OnPermissionRequestDeliveryFailed", script, StringComparison.Ordinal);
        Assert.Contains("receiveScreenShareData(payload, participant, _kind, topic, _encryptionType, participantIdentity)", script, StringComparison.Ordinal);
        Assert.Contains("const senderIdentity = participant?.identity || participantIdentity", script, StringComparison.Ordinal);
        Assert.Contains("canEditWhiteboard", script, StringComparison.Ordinal);
        Assert.Contains("ضبط سروری جلسه", File.ReadAllText(Path.Combine(WebRoot(), "Components", "Pages", "Room.razor")), StringComparison.Ordinal);
        Assert.Contains("ضبط برای من", File.ReadAllText(Path.Combine(WebRoot(), "Components", "Pages", "Room.razor")), StringComparison.Ordinal);
        Assert.Contains("export function setWhiteboardText", script, StringComparison.Ordinal);
        Assert.Contains("AudioPresets.speech", script, StringComparison.Ordinal);
        Assert.Contains("videoCaptureDefaults: { resolution: VideoPresets.h1080.resolution }", script, StringComparison.Ordinal);
        Assert.Contains("videoSimulcastLayers: [VideoPresets.h360, VideoPresets.h720]", script, StringComparison.Ordinal);
        Assert.Contains("publishData(bytes, { reliable: true, topic: whiteboardTopic, destinationIdentities })", script, StringComparison.Ordinal);
        Assert.DoesNotContain("adaptCameraQuality", script, StringComparison.Ordinal);
        var roomPage = File.ReadAllText(Path.Combine(WebRoot(), "Components", "Pages", "Room.razor"));
        Assert.Contains("نمایش کیفیت شبکه", roomPage, StringComparison.Ordinal);
        Assert.Contains("تنظیم کیفیت ویدئو", roomPage, StringComparison.Ordinal);
        Assert.Contains("گفت‌وگوی جلسه", roomPage, StringComparison.Ordinal);
        Assert.Contains("SendChatMessageAsync", roomPage, StringComparison.Ordinal);
        Assert.Contains("ListChatMessagesAsync", roomPage, StringComparison.Ordinal);
        Assert.Contains("role=\"log\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("1080p", roomPage, StringComparison.Ordinal);
        Assert.Contains("720p", roomPage, StringComparison.Ordinal);
        Assert.Contains("480p", roomPage, StringComparison.Ordinal);
        Assert.Contains("SetQualityModeAsync", roomPage, StringComparison.Ordinal);
        Assert.Contains("ارسال:", roomPage, StringComparison.Ordinal);
        Assert.Contains("OnConnectionQuality", roomPage, StringComparison.Ordinal);
        Assert.Contains("id=\"ksc-room-whiteboard-canvas\" @ref=\"_whiteboard\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("رسم دایره", roomPage, StringComparison.Ordinal);
        Assert.Contains("اجازهٔ اشتراک صفحه", roomPage, StringComparison.Ordinal);
        Assert.Contains("اجازهٔ وایت‌برد", roomPage, StringComparison.Ordinal);
        Assert.Contains("نوشتن متن", roomPage, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"رسم خط\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"رسم مستطیل\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"رسم دایره\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"رسم مثلث\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"رسم پیکان\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("ضخامت قلم وایت‌برد", roomPage, StringComparison.Ordinal);
        Assert.Contains("ذخیرهٔ تصویر", roomPage, StringComparison.Ordinal);
        Assert.Contains("رسم لوزی", roomPage, StringComparison.Ordinal);
        Assert.Contains("رسم پنج‌ضلعی", roomPage, StringComparison.Ordinal);
        Assert.Contains("رسم شش‌ضلعی", roomPage, StringComparison.Ordinal);
        Assert.Contains("رسم ستاره", roomPage, StringComparison.Ordinal);
        Assert.Contains("آدمک</button>", roomPage, StringComparison.Ordinal);
        Assert.Contains("کاربر</button>", roomPage, StringComparison.Ordinal);
        Assert.Contains("مانیتور</button>", roomPage, StringComparison.Ordinal);
        Assert.Contains("لپ‌تاپ</button>", roomPage, StringComparison.Ordinal);
        Assert.Contains("class=\"ksc-whiteboard-operations\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("عملیات وایت‌برد", roomPage, StringComparison.Ordinal);
        Assert.Contains("حذف انتخاب", roomPage, StringComparison.Ordinal);
        Assert.Contains("DeleteWhiteboardSelectionAsync", roomPage, StringComparison.Ordinal);
        Assert.Contains("با Shift چند آبجکت", roomPage, StringComparison.Ordinal);
        Assert.Contains("OnWhiteboardToolConsumed", roomPage, StringComparison.Ordinal);
        Assert.Contains("برای تغییر اندازه دستگیره‌های دور کادر را بکشید", roomPage, StringComparison.Ordinal);
        Assert.Contains("data-room-window-action=\"minimize\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("data-room-window-action=\"maximize\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("data-room-window-action=\"close\"", roomPage, StringComparison.Ordinal);
        Assert.Contains("OnRoomWindowCloseRequested", roomPage, StringComparison.Ordinal);
        Assert.Contains("class=\"ksc-whiteboard ksc-room-window", roomPage, StringComparison.Ordinal);
        Assert.Contains("_showWhiteboard", roomPage, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"import\s[^;]*from\s+['""](https?:)?//", script);
        Assert.DoesNotContain("import(\"http", script, StringComparison.Ordinal);
    }
}
