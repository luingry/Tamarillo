using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Tamarillo.Engines
{
    /// <summary>
    /// Who put a program where every account of the PC may create folders (C:\ffmpeg). It is used when it belongs
    /// to this user, to Windows or to an administrator. Ownership is what is checked, not write access: a folder
    /// made at the drive root inherits "Authenticated Users: Modify", so write access would refuse normal installs.
    /// </summary>
    internal static class FileOwnership
    {
        private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

        /// <summary>True if <paramref name="file"/> and every folder above it, short of the drive root, have a trusted owner.</summary>
        public static bool IsTrusted(string file)
        {
            if (!IsTrustedOwner(File.GetAccessControl(file, AccessControlSections.Owner)))
            {
                return false;
            }
            for (string folder = Path.GetDirectoryName(file); Path.GetDirectoryName(folder) != null; folder = Path.GetDirectoryName(folder))
            {
                if (!IsTrustedOwner(Directory.GetAccessControl(folder, AccessControlSections.Owner)))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsTrustedOwner(FileSystemSecurity security) =>
            security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && IsTrustedOwner(owner);

        internal static bool IsTrustedOwner(SecurityIdentifier owner)
        {
            SecurityIdentifier user;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                user = identity.User;
            }
            if (owner == user || owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
                || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.Value == TrustedInstaller)
            {
                return true;
            }
            return IsAdministrator(owner) || IsGone(owner, user);
        }

        /// <summary>An account this Windows no longer knows: files kept from before a reinstall. Never one of this user's own domain.</summary>
        private static bool IsGone(SecurityIdentifier owner, SecurityIdentifier user)
        {
            if (!owner.IsAccountSid() || owner.IsEqualDomainSid(user))
            {
                return false;
            }
            try
            {
                owner.Translate(typeof(NTAccount));
                return false;
            }
            catch (IdentityNotMappedException)
            {
                return true;
            }
            catch (SystemException)
            {
                return false; // could not ask
            }
        }

        private static bool IsAdministrator(SecurityIdentifier account)
        {
            string group = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount)).Value;
            group = group.Substring(group.IndexOf('\\') + 1); // localized name
            if (NetLocalGroupGetMembers(null, group, 0, out IntPtr members, -1, out int count, out _, IntPtr.Zero) != 0)
            {
                return false;
            }
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (new SecurityIdentifier(Marshal.ReadIntPtr(members, i * IntPtr.Size)) == account)
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                NetApiBufferFree(members);
            }
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetLocalGroupGetMembers(string server, string group, int level, out IntPtr buffer, int preferredLength, out int read, out int total, IntPtr resume);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);
    }
}
