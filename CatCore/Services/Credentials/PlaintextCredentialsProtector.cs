using System;

namespace CatCore.Services.Credentials
{
	/// <summary>
	/// No-op protector used on platforms without a native protection facility (Linux/macOS self-hosting) and in
	/// tests that need deterministic on-disk files. Credentials remain stored as plain JSON; the credentials
	/// provider logs a startup warning whenever this protector is active.
	/// </summary>
	internal sealed class PlaintextCredentialsProtector : ICredentialsProtector
	{
		/// <inheritdoc />
		public bool EncryptsAtRest => false;

		/// <inheritdoc />
		public CredentialsProtectStatus TryProtect(byte[] plaintext, out byte[]? protectedBytes, out Exception? failureException)
		{
			protectedBytes = plaintext;
			failureException = null;
			return CredentialsProtectStatus.Success;
		}

		/// <inheritdoc />
		public CredentialsUnprotectStatus TryUnprotect(byte[] protectedBytes, out byte[]? plaintext, out Exception? failureException)
		{
			// This protector never produces containers, but it still recognizes the shared container framing:
			// a CCRED file written by another platform or account must be preserved by the caller instead of
			// being mistaken for a legacy plaintext JSON file and overwritten with an empty one.
			plaintext = null;
			failureException = null;
			switch (CredentialsContainer.Identify(protectedBytes))
			{
				case CredentialsUnprotectStatus.NotCredentialsContainer:
					// Plaintext files are never framed as a container; the caller treats them as a legacy
					// plaintext JSON payload and parses them directly.
					return CredentialsUnprotectStatus.NotCredentialsContainer;

				case CredentialsUnprotectStatus.UnknownContainerVersion:
					return CredentialsUnprotectStatus.UnknownContainerVersion;

				default:
					// A supported-version container (or a truncated container header) that this protector has
					// no key material to decrypt. Report it as foreign/corrupt so the caller leaves it untouched.
					return CredentialsUnprotectStatus.ForeignOrCorruptContainer;
			}
		}
	}
}
