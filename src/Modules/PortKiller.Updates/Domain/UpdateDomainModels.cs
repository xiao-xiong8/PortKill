namespace PortKiller.Updates;

public enum UpdateStage { Idle, Disabled, Checking, Available, Downloading, Paused, Verifying, Ready, Latest, Failed, NoRelease }
public enum UpdateFailure { None, Network, Server, Integrity, Storage, Configuration, Unknown }

public sealed record ReleaseIdentity(string Version, long Sequence, string PayloadSha256, string PackageSha256)
{
    public static ReleaseIdentity From(UpdateManifest m) => new(
        UpdateManifest.ParseVersion(m.Version).ToString(4), m.Sequence,
        m.PayloadSha256.ToUpperInvariant(), m.Sha256.ToUpperInvariant());
}

public sealed record PreparedUpdate(UpdateManifest Manifest, string PackagePath, ReleaseIdentity Identity);

public sealed record UpdateSnapshot(UpdateStage Stage, string Message, UpdateManifest? Manifest = null,
    long DownloadedBytes = 0, double BytesPerSecond = 0, int Attempt = 1,
    UpdateFailure Failure = UpdateFailure.None, string ErrorDetail = "")
{
    public bool IsBusy => Stage is UpdateStage.Checking or UpdateStage.Downloading or UpdateStage.Verifying;
    public double Percent => Manifest?.Size > 0 ? Math.Clamp(100d * DownloadedBytes / Manifest.Size, 0, 100) : 0;
    public TimeSpan? Remaining => BytesPerSecond > 0 && Manifest is { } m ? TimeSpan.FromSeconds(Math.Max(0, m.Size - DownloadedBytes) / BytesPerSecond) : null;
}

internal sealed class TrustedRelease
{
    public int Schema { get; set; } = 1;
    public long Sequence { get; set; }
    public string Version { get; set; } = "";
    public string PayloadSha256 { get; set; } = "";
}
