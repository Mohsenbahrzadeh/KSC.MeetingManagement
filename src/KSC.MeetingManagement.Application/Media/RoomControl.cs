using System.Text.RegularExpressions;
using KSC.MeetingManagement.Application.Identity;
using KSC.MeetingManagement.Application.Meetings;
using KSC.MeetingManagement.Application.Participants;
using KSC.MeetingManagement.Application.Tenants;
using KSC.MeetingManagement.Domain.Meetings;
using KSC.MeetingManagement.Domain.Identity;

namespace KSC.MeetingManagement.Application.Media;

public sealed record RoomEntryDto(string Identity, RoomEntryKind Kind, string DisplayName, RoomEntryStatus Status, DateTimeOffset RequestedAtUtc)
{
    public static RoomEntryDto From(RoomEntry e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return new(e.Identity, e.Kind, e.DisplayName, e.Status, e.RequestedAtUtc);
    }
}

/// <summary>Persistence port for who stands at the door of which room. Implementations must only return entries of the current tenant.</summary>
public interface IRoomEntryRepository
{
    Task<RoomEntry?> FindAsync(Guid meetingId, string identity, CancellationToken cancellationToken);

    Task<IReadOnlyList<RoomEntry>> ListAsync(Guid meetingId, RoomEntryStatus? status, CancellationToken cancellationToken);

    Task AddAsync(RoomEntry entry, CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}

/// <summary>Acts on the live media room (end it, remove somebody). Best effort: the system stays correct without it because tokens are short-lived.</summary>
public interface IMediaRoomControl
{
    Task CloseRoomAsync(string room, CancellationToken cancellationToken);

    Task RemoveParticipantAsync(string room, string identity, CancellationToken cancellationToken);

    Task MuteAllParticipantsAsync(string room, string exceptIdentity, CancellationToken cancellationToken);

    Task SetScreenSharePermissionAsync(string room, string identity, bool allowed, CancellationToken cancellationToken);

    Task SetParticipantPublishSourcePermissionAsync(string room, string identity, string source, bool allowed, CancellationToken cancellationToken);

    Task<bool> SetRecordingAsync(string room, bool enabled, string? recordingPath, CancellationToken cancellationToken);
}

/// <summary>Used when no media server is configured.</summary>
public sealed class NoMediaRoomControl : IMediaRoomControl
{
    public Task CloseRoomAsync(string room, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RemoveParticipantAsync(string room, string identity, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task MuteAllParticipantsAsync(string room, string exceptIdentity, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SetScreenSharePermissionAsync(string room, string identity, bool allowed, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SetParticipantPublishSourcePermissionAsync(string room, string identity, string source, bool allowed, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> SetRecordingAsync(string room, bool enabled, string? recordingPath, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>Host actions on a room: let people in or refuse them, remove them, and close the room when the meeting ends.</summary>
public sealed partial class RoomControlService(
    IRoomEntryRepository entries,
    IMeetingRepository meetings,
    IParticipantRepository participants,
    Committees.ICommitteeRepository committees,
    IMembershipStore memberships,
    IMediaRoomControl room,
    ITenantContext tenant,
    ICurrentUser user,
    MediaOptions mediaOptions,
    IMeetingTranscriptionService transcription,
    TimeProvider clock)
{
    [GeneratedRegex("^[ug]-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentityPattern();

    public static bool IsValidIdentity(string? identity) => identity is not null && IdentityPattern().IsMatch(identity);

    public async Task<IReadOnlyList<RoomEntryDto>?> WaitingAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        if (await meetings.GetAsync(meetingId, cancellationToken) is null)
        {
            return null;
        }

        return (await entries.ListAsync(meetingId, RoomEntryStatus.Waiting, cancellationToken)).OrderBy(e => e.RequestedAtUtc).Select(RoomEntryDto.From).ToList();
    }

    public Task<RoomEntryDto?> AdmitAsync(Guid meetingId, string identity, CancellationToken cancellationToken) =>
        DecideAsync(meetingId, identity, e => e.Admit(user.RequiredUserId, clock.GetUtcNow()), cancellationToken);

    public Task<RoomEntryDto?> DenyAsync(Guid meetingId, string identity, CancellationToken cancellationToken) =>
        DecideAsync(meetingId, identity, e => e.Deny(user.RequiredUserId, clock.GetUtcNow()), cancellationToken);

    /// <summary>
    /// Removes a person: they are marked removed (so no new token is issued to them for this meeting) and, if a media server is
    /// connected, disconnected right away. Works for people who never asked yet, so a host can bar someone in advance.
    /// </summary>
    public async Task<RoomEntryDto?> RemoveAsync(Guid meetingId, string identity, CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(identity) || await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return null;
        }
        if (meeting.OrganizerId != user.RequiredUserId)
            throw new UnauthorizedAccessException("Only the meeting organizer may remove participants.");

        if (identity == $"u-{meeting.OrganizerId:N}")
        {
            return null;
        }

        var entry = await entries.FindAsync(meetingId, identity, cancellationToken);
        if (entry is null)
        {
            entry = new RoomEntry(Guid.NewGuid(), tenant.RequiredTenantId, meetingId, identity,
                identity.StartsWith('g') ? RoomEntryKind.Guest : RoomEntryKind.Member, string.Empty, clock.GetUtcNow());
            await entries.AddAsync(entry, cancellationToken);
        }

        entry.Remove(user.RequiredUserId, clock.GetUtcNow());
        await entries.SaveChangesAsync(cancellationToken);

        try
        {
            await room.RemoveParticipantAsync(MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId), identity, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The person is already barred from new tokens; disconnecting is best effort.
            Telemetry.KscTelemetry.RoomControlFailures.Add(1, new KeyValuePair<string, object?>("action", "remove"));
        }

        return RoomEntryDto.From(entry);
    }

    /// <summary>Closes the live room after the meeting ended. Never throws: the meeting is already over in our records.</summary>
    public async Task CloseRoomAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        try
        {
            await room.CloseRoomAsync(MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best effort; a connected person simply loses access when their token expires and they cannot get a new one.
            Telemetry.KscTelemetry.RoomControlFailures.Add(1, new KeyValuePair<string, object?>("action", "close"));
        }
    }

    /// <summary>Only the organizer of this meeting may mute every other participant.</summary>
    public async Task<bool> MuteAllAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        if (await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return false;
        }

        if (meeting.OrganizerId != user.RequiredUserId)
        {
            throw new UnauthorizedAccessException("Only the meeting organizer may mute all participants.");
        }

        var exceptIdentity = $"u-{meeting.OrganizerId:N}";
        try
        {
            await room.MuteAllParticipantsAsync(
                MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId),
                exceptIdentity,
                cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Telemetry.KscTelemetry.RoomControlFailures.Add(1, new KeyValuePair<string, object?>("action", "mute-all"));
            throw;
        }
    }

    /// <summary>The meeting organizer or assigned committee officer may grant the screen-share source.</summary>
    public async Task<bool> SetScreenSharePermissionAsync(Guid meetingId, string identity, bool allowed, CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(identity) || await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return false;
        }

        if (!await CanManageRoomAsync(meeting, cancellationToken))
        {
            throw new UnauthorizedAccessException("Only the meeting organizer or an assigned committee officer may manage screen sharing.");
        }

        if (meeting.Status is not (MeetingStatus.Scheduled or MeetingStatus.InProgress)) return false;

        if (identity == $"u-{meeting.OrganizerId:N}"
            || await IsRoomManagerIdentityAsync(meeting.Id, identity, cancellationToken)
            || await entries.FindAsync(meetingId, identity, cancellationToken) is { Status: RoomEntryStatus.Removed or RoomEntryStatus.Denied }
            || !await IsInvitedIdentityAsync(meetingId, identity, cancellationToken))
        {
            return false;
        }

        var invitee = await participants.FindByIdentityAsync(meetingId, identity, cancellationToken);
        if (invitee is null) return false;
        invitee.SetPermission("screen-share", allowed);
        await participants.SaveChangesAsync(cancellationToken);
        await room.SetParticipantPublishSourcePermissionAsync(
            MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId), identity, "SCREEN_SHARE", allowed, cancellationToken);
        return true;
    }

    public async Task<bool> SetMicrophonePermissionAsync(Guid meetingId, string identity, bool allowed, CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(identity) || await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return false;
        }

        if (!await CanManageRoomAsync(meeting, cancellationToken))
        {
            throw new UnauthorizedAccessException("Only the meeting organizer or an assigned committee officer may manage microphone permissions.");
        }

        if (meeting.Status is not (MeetingStatus.Scheduled or MeetingStatus.InProgress)) return false;

        if (identity == $"u-{meeting.OrganizerId:N}"
            || await IsRoomManagerIdentityAsync(meeting.Id, identity, cancellationToken)
            || await entries.FindAsync(meetingId, identity, cancellationToken) is { Status: RoomEntryStatus.Removed or RoomEntryStatus.Denied }
            || !await IsInvitedIdentityAsync(meetingId, identity, cancellationToken))
        {
            return false;
        }

        var invitee = await participants.FindByIdentityAsync(meetingId, identity, cancellationToken);
        if (invitee is null) return false;
        invitee.SetPermission("speak", allowed);
        await participants.SaveChangesAsync(cancellationToken);
        await room.SetParticipantPublishSourcePermissionAsync(
            MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId), identity, "MICROPHONE", allowed, cancellationToken);
        return true;
    }

    public async Task<bool> SetWhiteboardPermissionAsync(Guid meetingId, string identity, bool allowed, CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(identity) || await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
            return false;
        if (!await CanManageRoomAsync(meeting, cancellationToken))
            throw new UnauthorizedAccessException("Only the meeting organizer or an assigned committee officer may manage whiteboard permissions.");
        if (await meetings.GetAsync(meetingId, cancellationToken) is not { Status: MeetingStatus.Scheduled or MeetingStatus.InProgress }) return false;
        if (identity == $"u-{meeting.OrganizerId:N}"
            || await IsRoomManagerIdentityAsync(meetingId, identity, cancellationToken)
            || await entries.FindAsync(meetingId, identity, cancellationToken) is { Status: RoomEntryStatus.Removed or RoomEntryStatus.Denied }) return false;
        var invitee = await participants.FindByIdentityAsync(meetingId, identity, cancellationToken);
        if (invitee is null || invitee.Status is not (InvitationStatus.Invited or InvitationStatus.Accepted)) return false;
        invitee.SetPermission("whiteboard", allowed);
        await participants.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> SetFileSharePermissionAsync(Guid meetingId, string identity, bool allowed, CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(identity) || await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
            return false;
        if (!await CanManageRoomAsync(meeting, cancellationToken))
            throw new UnauthorizedAccessException("Only the meeting organizer or an assigned committee officer may manage file sharing permissions.");
        if (meeting.Status is not (MeetingStatus.Scheduled or MeetingStatus.InProgress)) return false;
        if (identity == $"u-{meeting.OrganizerId:N}"
            || await IsRoomManagerIdentityAsync(meetingId, identity, cancellationToken)
            || await entries.FindAsync(meetingId, identity, cancellationToken) is { Status: RoomEntryStatus.Removed or RoomEntryStatus.Denied }) return false;
        var invitee = await participants.FindByIdentityAsync(meetingId, identity, cancellationToken);
        if (invitee is null || invitee.Status is not (InvitationStatus.Invited or InvitationStatus.Accepted)) return false;
        invitee.SetPermission("file-share", allowed);
        await participants.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> CanManageRoomAsync(Guid meetingId, CancellationToken cancellationToken) =>
        await meetings.GetAsync(meetingId, cancellationToken) is { } meeting
        && await CanManageRoomAsync(meeting, cancellationToken);

    public async Task<bool> SetRecordingAsync(Guid meetingId, bool enabled, CancellationToken cancellationToken)
    {
        if (enabled && !mediaOptions.RecordingConfigured)
        {
            throw new InvalidOperationException("Recording is not configured: media credentials and recording path are required.");
        }

        if (await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return false;
        }

        if (meeting.OrganizerId != user.RequiredUserId)
        {
            throw new UnauthorizedAccessException("Only the meeting organizer may control recording.");
        }

        return await room.SetRecordingAsync(
            MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId), enabled,
            mediaOptions.RecordingPath, cancellationToken);
    }

    public async Task<MeetingTranscript?> GetTranscriptAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        if (await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting) return null;
        if (meeting.OrganizerId != user.RequiredUserId)
            throw new UnauthorizedAccessException("Only the meeting organizer may access the transcript.");
        return await transcription.GetLatestAsync(
            MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId), meetingId, cancellationToken);
    }

    public async Task<MeetingTranscript?> TranscribeAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        if (await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting) return null;
        if (meeting.OrganizerId != user.RequiredUserId)
            throw new UnauthorizedAccessException("Only the meeting organizer may transcribe the recording.");
        if (!mediaOptions.TranscriptionConfigured || !transcription.IsConfigured)
            throw new InvalidOperationException("Local transcription is not configured.");
        return await transcription.TranscribeAsync(
            MediaAccessService.RoomName(tenant.RequiredTenantId, meetingId), meetingId, cancellationToken);
    }

    private async Task<bool> IsInvitedIdentityAsync(Guid meetingId, string identity, CancellationToken cancellationToken)
    {
        var invited = await participants.ListAsync(meetingId, cancellationToken);
        if (identity.StartsWith("u-", StringComparison.Ordinal)
            && Guid.TryParseExact(identity.AsSpan(2), "N", out var userId))
        {
            return invited.Any(p => p.UserId == userId && p.Status is InvitationStatus.Invited or InvitationStatus.Accepted);
        }

        return identity.StartsWith("g-", StringComparison.Ordinal)
            && Guid.TryParseExact(identity.AsSpan(2), "N", out var guestId)
            && invited.Any(p => p.Id == guestId && p.Kind == ParticipantKind.Guest && p.Status is InvitationStatus.Invited or InvitationStatus.Accepted);
    }

    private async Task<bool> CanManageRoomAsync(Meeting meeting, CancellationToken cancellationToken)
    {
        if (await memberships.FindAsync(tenant.RequiredTenantId, user.RequiredUserId, cancellationToken) is not { IsActive: true } membership) return false;
        if (meeting.OrganizerId == user.RequiredUserId) return true;
        if (meeting.CommitteeId is not { } committeeId) return membership.HasRole(Roles.Secretary);
        var committee = await committees.GetAsync(committeeId, cancellationToken);
        return committee is { IsActive: true }
            && committee.Members.Any(member => member.UserId == user.RequiredUserId
                && member.Role is CommitteeRole.Secretary or CommitteeRole.Chair);
    }

    public async Task<bool> IsRoomManagerIdentityAsync(Guid meetingId, string identity, CancellationToken cancellationToken)
    {
        if (await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting) return false;
        if (!identity.StartsWith("u-", StringComparison.Ordinal)
            || !Guid.TryParseExact(identity.AsSpan(2), "N", out var userId)) return false;
        if (await memberships.FindAsync(tenant.RequiredTenantId, userId, cancellationToken) is not { IsActive: true } membership) return false;
        if (meeting.OrganizerId == userId) return true;
        if (meeting.CommitteeId is not { } committeeId) return membership.HasRole(Roles.Secretary);
        var committee = await committees.GetAsync(committeeId, cancellationToken);
        return committee is { IsActive: true }
            && committee.Members.Any(member => member.UserId == userId
                && member.Role is CommitteeRole.Secretary or CommitteeRole.Chair);
    }

    private async Task<RoomEntryDto?> DecideAsync(Guid meetingId, string identity, Action<RoomEntry> decide, CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(identity) || await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return null;
        }
        if (meeting.OrganizerId != user.RequiredUserId)
            throw new UnauthorizedAccessException("Only the meeting organizer may manage the lobby.");
        if (await entries.FindAsync(meetingId, identity, cancellationToken) is not { } entry)
        {
            return null;
        }

        decide(entry);
        await entries.SaveChangesAsync(cancellationToken);
        return RoomEntryDto.From(entry);
    }
}
