using System.Text;

namespace CatCore.Services.Credentials
{
	/// <summary>
	/// Shared framing of the CatCore credentials container. Protectors that write containers use this to
	/// produce the header, and every protector (including ones that cannot decrypt containers on this
	/// platform) uses it to recognize the framing so a container written under a different platform or
	/// account is never mistaken for a legacy plaintext JSON file and overwritten.
	/// </summary>
	internal static class CredentialsContainer
	{
		/// <summary>
		/// Byte marker that identifies a CatCore credentials container. A stored file without this marker is
		/// treated as a legacy plaintext JSON file.
		/// </summary>
		internal static readonly byte[] Magic = Encoding.ASCII.GetBytes("CCRED");

		/// <summary>
		/// The container layout version introduced together with DPAPI-based protection. Bumping this allows a
		/// future container layout to be told apart from this one.
		/// </summary>
		internal const byte CurrentVersion = 1;

		/// <summary>
		/// Length of the container header: the magic marker followed by one version byte.
		/// </summary>
		internal const int HeaderLength = 5 + 1; // Magic ("CCRED") + version byte

		/// <summary>
		/// Identifies the framing of the given at-rest bytes. Returns <see cref="CredentialsUnprotectStatus.Success"/>
		/// when the bytes start with a supported-version container header (the caller still has to decrypt the
		/// payload), <see cref="CredentialsUnprotectStatus.UnknownContainerVersion"/> for a container written with
		/// a different version, <see cref="CredentialsUnprotectStatus.ForeignOrCorruptContainer"/> for a container
		/// whose header is truncated, and <see cref="CredentialsUnprotectStatus.NotCredentialsContainer"/> when the
		/// bytes are not a container at all.
		/// </summary>
		internal static CredentialsUnprotectStatus Identify(byte[] bytes)
		{
			if (bytes.Length < Magic.Length || !BytesStartWith(bytes, Magic))
			{
				return CredentialsUnprotectStatus.NotCredentialsContainer;
			}

			if (bytes.Length < HeaderLength)
			{
				// Starts like a container but is missing the version byte, so it is truncated or corrupt.
				return CredentialsUnprotectStatus.ForeignOrCorruptContainer;
			}

			if (bytes[Magic.Length] != CurrentVersion)
			{
				return CredentialsUnprotectStatus.UnknownContainerVersion;
			}

			return CredentialsUnprotectStatus.Success;
		}

		private static bool BytesStartWith(byte[] bytes, byte[] prefix)
		{
			for (var i = 0; i < prefix.Length; i++)
			{
				if (bytes[i] != prefix[i])
				{
					return false;
				}
			}

			return true;
		}
	}
}
