using System.Runtime.InteropServices;
using System.Text;

namespace app
{
    /// <summary>Thin wrapper over the Windows Credential Manager (Advapi32) generic credentials.</summary>
    public static class WinCredNative
    {
        // Windows CredWriteW enforces CRED_MAX_CREDENTIAL_BLOB_SIZE = 5 * 512 = 2560 bytes.
        public const int MaxBlobBytes = 2560;

        [DllImport("Advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredRead(string target, int type, int reservedFlag, out IntPtr pCredential);

        [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredWrite([In] ref CREDENTIAL userCredential, uint flags);

        [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredDelete(string target, int type, int reservedFlag);

        [DllImport("Advapi32.dll", EntryPoint = "CredEnumerateW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredEnumerate(string? filter, int flag, out int count, out IntPtr pCredentials);

        [DllImport("Advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
        private static extern void CredFree(IntPtr cred);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        public static string? Read(string target)
        {
            if (!CredRead(target, 1, 0, out IntPtr pCred))
            {
                return null;
            }

            try
            {
                var c = Marshal.PtrToStructure<CREDENTIAL>(pCred);
                if (c.CredentialBlobSize <= 0 || c.CredentialBlob == IntPtr.Zero)
                {
                    return string.Empty;
                }

                byte[] bytes = new byte[c.CredentialBlobSize];
                Marshal.Copy(c.CredentialBlob, bytes, 0, c.CredentialBlobSize);
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                CredFree(pCred);
            }
        }

        public static bool Write(string target, string userName, string blob) => Write(target, userName, blob, out _);

        public static bool Write(string target, string userName, string blob, out int lastError)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(blob);
            if (bytes.Length > MaxBlobBytes)
            {
                lastError = 87; // ERROR_INVALID_PARAMETER (exceeds CRED_MAX_CREDENTIAL_BLOB_SIZE)
                return false;
            }

            IntPtr pBlob = bytes.Length > 0 ? Marshal.AllocHGlobal(bytes.Length) : IntPtr.Zero;
            try
            {
                if (pBlob != IntPtr.Zero)
                {
                    Marshal.Copy(bytes, 0, pBlob, bytes.Length);
                }

                var c = new CREDENTIAL
                {
                    Flags = 0,
                    Type = 1, // CRED_TYPE_GENERIC
                    TargetName = target,
                    UserName = userName,
                    CredentialBlobSize = bytes.Length,
                    CredentialBlob = pBlob,
                    Persist = 2 // CRED_PERSIST_LOCAL_MACHINE
                };

                bool ok = CredWrite(ref c, 0);
                lastError = ok ? 0 : Marshal.GetLastWin32Error();
                return ok;
            }
            finally
            {
                if (pBlob != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(pBlob);
                }
            }
        }

        public static bool Delete(string target)
        {
            return CredDelete(target, 1, 0);
        }

        public static List<string> ListTargets(string prefix)
        {
            var list = new List<string>();
            if (!CredEnumerate(null, 0, out int count, out IntPtr pCreds))
            {
                return list;
            }

            try
            {
                IntPtr[] ptrs = new IntPtr[count];
                Marshal.Copy(pCreds, ptrs, 0, count);
                for (int i = 0; i < count; i++)
                {
                    var c = Marshal.PtrToStructure<CREDENTIAL>(ptrs[i]);
                    if (c.TargetName != null && c.TargetName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(c.TargetName);
                    }
                }
            }
            finally
            {
                CredFree(pCreds);
            }
            return list;
        }
    }
}
