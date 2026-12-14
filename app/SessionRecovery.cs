namespace app;

internal sealed class SessionExpiredException(SnapshotStatus status) : InvalidOperationException(
    status == SnapshotStatus.RefreshUnavailable
        ? "Phiên đã hết hạn và máy chưa cấu hình OAuth để tự làm mới."
        : "Không còn phiên hợp lệ cho tài khoản này.");

// The normal profile is the newest session. Keep one independently verified fallback
// per Windows user, outside the profile enumeration used for display and export.
internal sealed class SessionRecovery(
    Func<string, string?> read, Func<string, string, bool> write, Func<string, bool> delete)
{
    internal static readonly SessionRecovery Windows = new(WinCredNative.Read,
        (target, blob) => WinCredNative.Write(target, GoogleAccountService.CredentialUserName, blob),
        WinCredNative.Delete);

    internal static string BackupTarget(string email) => "AntigravitySwitcher:recovery:" + SessionLaunch.AccountKey(email);
    public bool HasBackup(string email) => !string.IsNullOrEmpty(read(BackupTarget(email)));

    private static bool Matches(string? first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static bool SameTokens(string? first, string? second)
    {
        var a = GoogleAccountService.ParseBlob(first);
        var b = GoogleAccountService.ParseBlob(second);
        return a.RefreshToken == b.RefreshToken && a.AccessToken == b.AccessToken && a.ExpiryUtc == b.ExpiryUtc;
    }

    public void Forget(string target)
    {
        if (GoogleAccountService.EmailFromTarget(target) is not { } email) return;
        string backup = BackupTarget(email);
        if (read(backup) != null && !delete(backup))
            throw new InvalidOperationException("Không xóa được bản dự phòng trong Windows Credential Manager.");
    }

    public void SeedVerified(string email, string blob)
    {
        var session = GoogleAccountService.ParseBlob(blob);
        if (session.RefreshToken == null || !Matches(session.StoredEmail, email)) return;
        var backup = BackupTarget(email);
        if (read(backup) == null && read(GoogleAccountService.ProfileTargetFor(email)) == blob)
            Store(backup, blob, null);
    }

    public bool ContainsGrant(string target, string refresh)
    {
        if (GoogleAccountService.EmailFromTarget(target) is not { } email) return false;
        if (GoogleAccountService.ParseBlob(read(target)).RefreshToken == refresh) return true;
        var saved = GoogleAccountService.ParseBlob(read(BackupTarget(email)));
        return Matches(saved.StoredEmail, email) && saved.RefreshToken == refresh;
    }

    public void SaveVerified(string email, string blob, string? expected, bool previousVerified, bool restored = false)
    {
        var target = GoogleAccountService.ProfileTargetFor(email);
        string backup = BackupTarget(email);
        var current = read(target);
        if (current != expected)
            throw new InvalidOperationException("Hồ sơ đã thay đổi trong lúc kiểm tra. Hãy làm mới và thử lại.");

        var profile = GoogleAccountService.WithEmail(blob, email);
        var previous = GoogleAccountService.ParseBlob(current);
        var incoming = GoogleAccountService.ParseBlob(profile);
        if (!Matches(incoming.StoredEmail, email) || incoming.RefreshToken == null)
            throw new InvalidOperationException("Phiên chưa đầy đủ. Đã giữ nguyên hồ sơ cũ.");

        var reserve = read(backup);
        // A newly issued login can replace a separate, known-good grant. Keep that one
        // instead of copying a broken primary over the only working recovery session.
        var reserved = GoogleAccountService.ParseBlob(reserve);
        if (!restored && previousVerified && previous.RefreshToken != null && Matches(previous.StoredEmail, email) &&
            (previous.RefreshToken != incoming.RefreshToken ||
             (previous.AccessToken != incoming.AccessToken && (reserve == null || reserved.RefreshToken == incoming.RefreshToken))))
            Store(backup, current!, reserve);
        else if (restored || reserve == null || SameTokens(reserve, blob))
            Store(backup, profile, reserve);

        Store(target, profile, current);
    }

    private void Store(string target, string value, string? original)
    {
        if (value != original && !write(target, value))
            throw new InvalidOperationException("Không lưu được phiên vào Windows Credential Manager. Chưa đổi tài khoản.");
    }

    public async Task<(SessionCheck Result, bool Recovered)> ResolveAsync(
        string email, string? primary, Func<string, Task<SessionCheck>> verify)
    {
        async Task<SessionCheck> CheckAsync(string blob)
        {
            if (GoogleAccountService.ParseBlob(blob).RefreshToken == null)
                return new SessionCheck(SnapshotStatus.NeedsLogin, blob);
            var check = await verify(blob);
            if (check.Status == SnapshotStatus.Ok && !Matches(check.Email, email))
                throw new InvalidOperationException("Google xác nhận email khác với hồ sơ. Đã dừng để tránh đổi nhầm tài khoản.");
            return check;
        }

        var result = await CheckAsync(primary ?? "");
        if (!result.CanRetry) return (result, false);
        string? backup = read(BackupTarget(email));
        if (string.IsNullOrEmpty(backup) || SameTokens(primary, backup)) return (result, false);
        var saved = GoogleAccountService.ParseBlob(backup);
        if (!Matches(saved.StoredEmail, email) || saved.RefreshToken == null)
            throw new InvalidOperationException("Bản dự phòng không khớp với hồ sơ. Đã dừng khôi phục.");
        if (GoogleAccountService.ParseBlob(primary).RefreshToken == saved.RefreshToken &&
            (saved.AccessToken == null || saved.ExpiryUtc == null || saved.ExpiryUtc <= DateTime.UtcNow))
            return (result, false);

        var retry = await CheckAsync(backup);
        return (retry, retry.Status == SnapshotStatus.Ok);
    }
}
