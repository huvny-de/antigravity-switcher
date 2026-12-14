using System.IO;

namespace app
{
    /// <summary>The live Windows entry selected for one operation, including when signed out.</summary>
    internal sealed class LiveCredential
    {
        internal const string LegacyTarget = "gemini:antigravity";
        internal const string UnifiedTarget = "gemini:antigravity-unified";

        public string Target { get; }
        public string? Blob { get; }
        public bool IsUnified => Target == UnifiedTarget;
        public string UserName => IsUnified ? "antigravity-unified" : GoogleAccountService.CredentialUserName;

        private LiveCredential(string target, string? blob)
        {
            Target = target;
            Blob = string.IsNullOrWhiteSpace(blob) ? null : blob;
        }

        // Antigravity can migrate while Switcher is running. Never cache the chosen target.
        public static LiveCredential Read() => Resolve(WinCredNative.Read, File.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-unified-session")));

        internal static LiveCredential Resolve(Func<string, string?> read, bool unifiedMarker)
        {
            // 2.40 can leave a valid but unrelated legacy sign-in behind. After migration,
            // a missing unified entry means signed out, even if the legacy entry still exists.
            string? unified = read(UnifiedTarget);
            if (unifiedMarker || unified != null)
                return new LiveCredential(UnifiedTarget, unified);

            return new LiveCredential(LegacyTarget, read(LegacyTarget));
        }

        public bool SameSession(LiveCredential other)
        {
            if (Target != other.Target) return false;
            if (Blob == other.Blob) return true;
            // A background access-token renewal is fine. A different login is not.
            string? refresh = GoogleAccountService.ParseBlob(Blob).RefreshToken;
            return refresh != null && refresh == GoogleAccountService.ParseBlob(other.Blob).RefreshToken;
        }

        public async Task<(string Email, string Profile)> PrepareBackupAsync(
            Func<string, string, Task<SessionCheck>> verify, Func<LiveCredential> readCurrent,
            string? expectedEmail = null)
        {
            if (Blob == null)
                throw new InvalidOperationException("Chưa có phiên. Hãy đăng nhập Antigravity rồi bấm Lưu lại.");
            if (string.IsNullOrWhiteSpace(GoogleAccountService.ParseBlob(Blob).RefreshToken))
                throw new InvalidOperationException("Phiên không đầy đủ. Hãy đăng nhập lại Antigravity trước khi lưu.");

            // id_token_email may belong to the previous login. Only use the verified identity.
            var result = await verify(Target, Blob);
            string? email = result.Email;
            if (result.CanRetry) throw new SessionExpiredException(result.Status);
            if (string.IsNullOrWhiteSpace(email))
                throw new InvalidOperationException("Không xác minh được với Google. Hãy kiểm tra kết nối rồi thử lại.");
            if (expectedEmail != null && !string.Equals(expectedEmail, email, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Email Google của phiên Antigravity khác email đã nhập. Chưa lưu tài khoản.");

            var current = readCurrent();
            if (!SameSession(current) || current.Blob == null)
                throw new InvalidOperationException("Phiên Antigravity đã thay đổi. Hãy thử lại.");
            // A grant can rotate the refresh token without changing the live Windows entry.
            var refreshed = GoogleAccountService.ParseBlob(result.Blob);
            var latest = current.Blob == Blob ||
                refreshed.RefreshToken != GoogleAccountService.ParseBlob(Blob).RefreshToken ||
                refreshed.ExpiryUtc > GoogleAccountService.ParseBlob(current.Blob).ExpiryUtc
                ? result.Blob : current.Blob;
            return (email, GoogleAccountService.WithEmail(latest, email));
        }

        public string PrepareForSwitch(string profile, string email) =>
            GoogleAccountService.WithEmail(profile, email, unified: IsUnified);
    }
}
