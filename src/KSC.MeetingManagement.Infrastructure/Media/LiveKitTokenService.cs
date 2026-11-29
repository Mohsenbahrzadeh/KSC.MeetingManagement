using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KSC.MeetingManagement.Application.Media;

namespace KSC.MeetingManagement.Infrastructure.Media;

/// <summary>HS256 JWT signing shared by participant tokens and server API tokens.</summary>
internal static class LiveKitJwt
{
    public static string Sign(string secret, IReadOnlyDictionary<string, object?> payload)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["alg"] = "HS256", ["typ"] = "JWT" }));
        var body = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signingInput = $"{header}.{body}";
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(signingInput));
        return $"{signingInput}.{Base64Url(signature)}";
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Signs LiveKit access tokens (HS256 JWT with a "video" grant). Tokens are short-lived and bound to one room and one identity.
/// </summary>
public sealed class LiveKitTokenService(MediaOptions options, TimeProvider clock) : IMediaTokenService
{
    private const int MaxNameLength = 100;
    private static readonly string[] HostSources = ["camera", "microphone", "screen_share", "screen_share_audio"];
    private static readonly string[] RoomManagerSources = ["camera", "microphone", "screen_share", "screen_share_audio"];
    private static readonly string[] ParticipantSources = ["camera"];

    public bool IsConfigured => options.IsComplete;

    public MediaToken Issue(MediaTokenRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsConfigured)
        {
            throw new InvalidOperationException("The media server is not configured.");
        }

        RequireToken(request.Room, nameof(request.Room), 200);
        RequireToken(request.Identity, nameof(request.Identity), 128);
        if (!Enum.IsDefined(request.Role))
        {
            throw new ArgumentException("Unknown media role.", nameof(request));
        }

        var maxLifetime = TimeSpan.FromMinutes(MediaOptions.MaxLifetimeMinutes);
        if (request.Lifetime <= TimeSpan.Zero || request.Lifetime > maxLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"Token lifetime must be between 1 second and {MediaOptions.MaxLifetimeMinutes} minutes.");
        }

        var now = clock.GetUtcNow();
        var expires = now + request.Lifetime;
        var payload = new Dictionary<string, object?>
        {
            ["iss"] = options.ApiKey,
            ["sub"] = request.Identity,
            ["name"] = CleanName(request.DisplayName),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = expires.ToUnixTimeSeconds(),
            ["video"] = Grant(request.Room, request),
        };

        return new MediaToken(Sign(payload), options.ServerUrl!, request.Room, request.Identity, request.Role, expires, string.Empty);
    }

    private static Dictionary<string, object> Grant(string room, MediaTokenRequest request)
    {
        var role = request.Role;
        var grant = new Dictionary<string, object>
        {
            ["room"] = room,
            ["roomJoin"] = true,
            ["canSubscribe"] = true,
            ["canPublish"] = role != MediaRole.Observer,
            // Publishers need reliable data for whiteboard synchronization and organizer-mediated screen-share requests.
            ["canPublishData"] = role != MediaRole.Observer,
            ["canUpdateOwnMetadata"] = false,
            ["roomAdmin"] = role == MediaRole.Host,
            ["roomCreate"] = false,
            ["roomList"] = false,
            ["roomRecord"] = false,
            ["hidden"] = false,
            ["recorder"] = false,
        };

        if (role != MediaRole.Observer)
        {
            var hasMicrophonePermission = request.Role is MediaRole.Participant or MediaRole.Guest
                && request.MicrophonePermissionIdentities?.Contains(request.Identity, StringComparer.Ordinal) == true;
            var hasScreenSharePermission = request.Role is MediaRole.Participant or MediaRole.Guest
                && request.ScreenSharePermissionIdentities?.Contains(request.Identity, StringComparer.Ordinal) == true;
            grant["canPublishSources"] = role switch
            {
                MediaRole.Host => HostSources,
                MediaRole.RoomManager => RoomManagerSources,
                MediaRole.Participant or MediaRole.Guest => ParticipantSources
                    .Concat(hasMicrophonePermission ? ["microphone"] : [])
                    .Concat(hasScreenSharePermission ? ["screen_share", "screen_share_audio"] : [])
                    .ToArray(),
                _ => ParticipantSources
            };
        }

        return grant;
    }

    private string Sign(Dictionary<string, object?> payload) => LiveKitJwt.Sign(options.ApiSecret!, payload);

    private static void RequireToken(string value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            throw new ArgumentException($"{name} must be 1-{maxLength} characters of letters, digits, '-', '_' or '.'.", name);
        }
    }

    private static string CleanName(string? name)
    {
        var cleaned = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
        {
            return "participant";
        }

        return cleaned.Length > MaxNameLength ? cleaned[..MaxNameLength] : cleaned;
    }
}
