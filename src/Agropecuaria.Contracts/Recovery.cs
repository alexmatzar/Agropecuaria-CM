namespace Agropecuaria.Contracts;

public sealed record RecoveryCheckpoint(Guid RecoveryId, Guid SourceDeviceId, long BaseCursor, string? BaseHash,
    long IncludedSequence, long AcknowledgedSequence, long LastSequence);
public sealed record RecoveryProgress(Guid RecoveryId, string Stage, long OriginalPending, long AlreadyDelivered,
    long Requeued, long Remaining);
public sealed record RecoveryResponse(RecoveryProgress? Recovery);
public sealed record BackupStatus(bool Enabled, int IntervalMinutes, DateTimeOffset? LastBackupUtc,
    long? PendingAtBackup, bool MirrorConfigured, DateTimeOffset? LastMirrorUtc, string? ErrorCode);
