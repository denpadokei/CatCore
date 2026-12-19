using System;
using System.Runtime.InteropServices;

namespace CatCore.Services.Credentials
{
	/// <summary>
	/// Best-effort restriction of the credentials file and its data directory to the owner on Unix-like
	/// platforms. Windows relies on the ACL of the user profile directory instead; there these helpers are
	/// no-ops.
	/// </summary>
	internal static class CredentialsFilePermissions
	{
		/// <summary>
		/// Owner read/write only (0600 in octal). Group and other users must not be able to read credentials
		/// stored without encryption, such as on Linux or macOS where no platform-native protector exists.
		/// </summary>
		private const uint OwnerReadWriteOnlyMode = 0x180; // 0600 octal

		/// <summary>
		/// Owner access only (0700 in octal). Prevents other local users from listing or opening temporary
		/// files created in the data directory before their own permissions are restricted.
		/// </summary>
		private const uint OwnerOnlyDirectoryMode = 0x1C0; // 0700 octal

		[DllImport("libc", EntryPoint = "chmod", SetLastError = true, CharSet = CharSet.Ansi)]
		private static extern int Chmod(string pathname, uint mode);

		/// <summary>
		/// Restricts the given file to owner read/write permissions. Returns <c>true</c> on success or on
		/// Windows (no-op); on failure returns <c>false</c> and a short diagnostic in <paramref name="errorMessage"/>.
		/// </summary>
		public static bool TryRestrictToOwner(string filePath, out string? errorMessage)
		{
			return TryChmod(filePath, OwnerReadWriteOnlyMode, out errorMessage);
		}

		/// <summary>
		/// Restricts the given directory to owner-only permissions. Returns <c>true</c> on success or on
		/// Windows (no-op); on failure returns <c>false</c> and a short diagnostic in <paramref name="errorMessage"/>.
		/// </summary>
		public static bool TryRestrictDirectoryToOwner(string directoryPath, out string? errorMessage)
		{
			return TryChmod(directoryPath, OwnerOnlyDirectoryMode, out errorMessage);
		}

		private static bool TryChmod(string path, uint mode, out string? errorMessage)
		{
			errorMessage = null;
			if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
			{
				return true;
			}

			try
			{
				if (Chmod(path, mode) == 0)
				{
					return true;
				}

				errorMessage = $"chmod failed with errno {Marshal.GetLastWin32Error()}";
				return false;
			}
			catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is BadImageFormatException)
			{
				errorMessage = $"{e.GetType().Name}: {e.Message}";
				return false;
			}
		}
	}
}
