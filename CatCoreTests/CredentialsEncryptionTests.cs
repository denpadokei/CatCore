using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CatCore.Models.Credentials;
using CatCore.Services;
using CatCore.Services.Credentials;
using CatCore.Services.Interfaces;
using FluentAssertions;
using Serilog;
using Xunit;

namespace CatCoreTests
{
	/// <summary>
	/// Tests for the at-rest protection of the credentials file: migration of legacy plaintext files to the
	/// DPAPI-protected container format, preservation of files that cannot be unprotected, persistence
	/// failure handling and owner-only permissions on Unix. Tests that require DPAPI or Unix tooling disable
	/// themselves on unsupported platforms.
	/// </summary>
	public class CredentialsEncryptionTests : IDisposable
	{
		private static readonly byte[] Magic = DpapiCredentialsProtector.Magic;

		private readonly string _dataPath;

		public CredentialsEncryptionTests()
		{
			_dataPath = Path.Combine(Path.GetTempPath(), "catcore-cred-tests-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_dataPath);
		}

		private string CredentialsFilePath => Path.Combine(_dataPath, "CatCoreCredentials - Test.json");

		private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

		private TestCredentialsProvider CreateProvider(ICredentialsProtector protector)
		{
			return new TestCredentialsProvider(new LoggerConfiguration().CreateLogger(), new TestKittenPathProvider(_dataPath), protector);
		}

		private static byte[] SerializeTestCredentials(TestCredentials credentials)
		{
			return JsonSerializer.SerializeToUtf8Bytes(credentials, new JsonSerializerOptions { WriteIndented = true });
		}

		private TestCredentials? ReadStoredCredentials(ICredentialsProtector protector)
		{
			var fileBytes = File.ReadAllBytes(CredentialsFilePath);
			protector.TryUnprotect(fileBytes, out var jsonBytes).Should().Be(CredentialsUnprotectStatus.Success);
			return JsonSerializer.Deserialize<TestCredentials>(jsonBytes!);
		}

		private static byte[] CreateContainer(byte version, int payloadLength)
		{
			var container = new byte[CredentialsContainer.HeaderLength + payloadLength];
			Buffer.BlockCopy(CredentialsContainer.Magic, 0, container, 0, CredentialsContainer.Magic.Length);
			container[CredentialsContainer.Magic.Length] = version;
			for (var i = 0; i < payloadLength; i++)
			{
				container[CredentialsContainer.HeaderLength + i] = (byte)(i * 7 + 13);
			}

			return container;
		}

		[DllImport("libc", EntryPoint = "chmod", SetLastError = true, CharSet = CharSet.Ansi)]
		private static extern int UnixChmod(string pathname, uint mode);

		private static string GetUnixPermissions(string filePath)
		{
			var statArguments = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
				? new[] { "-f", "%Lp", filePath }
				: new[] { "-c", "%a", filePath };
			var startInfo = new ProcessStartInfo("stat")
			{
				RedirectStandardOutput = true,
				UseShellExecute = false,
			};
			foreach (var argument in statArguments)
			{
				startInfo.ArgumentList.Add(argument);
			}

			using var process = Process.Start(startInfo)!;
			var output = process.StandardOutput.ReadToEnd().Trim();
			process.WaitForExit();
			return output;
		}

		[Fact]
		public void LegacyPlaintextFileIsMigratedToProtectedContainer()
		{
			if (!IsWindows)
			{
				return; // DPAPI is only available on Windows; the CI test job for CatCore runs on Windows.
			}

			var legacyBytes = SerializeTestCredentials(new TestCredentials("dummy-access-token-1", "dummy-refresh-token-1"));
			File.WriteAllBytes(CredentialsFilePath, legacyBytes);

			var provider = CreateProvider(new DpapiCredentialsProtector());

			// The tokens were already loaded before migration: no re-login is required.
			provider.Current.AccessToken.Should().Be("dummy-access-token-1");
			provider.Current.RefreshToken.Should().Be("dummy-refresh-token-1");

			// The file was replaced by a CatCore container, not plaintext JSON.
			var storedBytes = File.ReadAllBytes(CredentialsFilePath);
			storedBytes.Length.Should().BeGreaterThanOrEqualTo(Magic.Length + 1);
			Encoding.ASCII.GetString(storedBytes, 0, Magic.Length).Should().Be("CCRED");
			storedBytes[Magic.Length].Should().Be(DpapiCredentialsProtector.ContainerVersion);

			// No trace of the tokens may remain in the file itself.
			Encoding.ASCII.GetString(storedBytes).Should().NotContain("dummy-access-token-1").And.NotContain("dummy-refresh-token-1");

			// No leftover temporary migration files.
			Directory.GetFiles(_dataPath, "*.tmp-*").Should().BeEmpty();
		}

		[Fact]
		public void ProtectedContainerRoundTripsThroughStoreAndLoad()
		{
			if (!IsWindows)
			{
				return; // DPAPI is only available on Windows; the CI test job for CatCore runs on Windows.
			}

			var provider = CreateProvider(new DpapiCredentialsProtector());
			provider.TryUpdate(new TestCredentials("dummy-access-token-2", "dummy-refresh-token-2")).Should().BeTrue();

			// A second provider instance reads the same file through real DPAPI.
			var reloaded = CreateProvider(new DpapiCredentialsProtector());
			reloaded.Current.AccessToken.Should().Be("dummy-access-token-2");
			reloaded.Current.RefreshToken.Should().Be("dummy-refresh-token-2");
		}

		[Fact]
		public void ForeignContainerCannotBeReadAndFileIsPreserved()
		{
			if (!IsWindows)
			{
				return; // DPAPI is only available on Windows; the CI test job for CatCore runs on Windows.
			}

			// A container with a valid header but a payload that DPAPI cannot decrypt. This simulates a file
			// that was written under a different Windows account or on a different machine.
			var foreignBytes = CreateContainer(DpapiCredentialsProtector.ContainerVersion, 32);

			File.WriteAllBytes(CredentialsFilePath, foreignBytes);

			var provider = CreateProvider(new DpapiCredentialsProtector());

			// The session starts without credentials...
			provider.Current.AccessToken.Should().BeNull();
			provider.Current.RefreshToken.Should().BeNull();

			// ...but the unreadable file must be preserved untouched.
			File.ReadAllBytes(CredentialsFilePath).Should().Equal(foreignBytes);
		}

		[Fact]
		public void UnknownContainerVersionCannotBeReadAndFileIsPreserved()
		{
			if (!IsWindows)
			{
				return; // DPAPI is only available on Windows; the CI test job for CatCore runs on Windows.
			}

			var futureBytes = CreateContainer(99, 8); // A container version this build does not know.

			File.WriteAllBytes(CredentialsFilePath, futureBytes);

			var provider = CreateProvider(new DpapiCredentialsProtector());

			provider.Current.AccessToken.Should().BeNull();

			// A file from a future version must be preserved untouched as well.
			File.ReadAllBytes(CredentialsFilePath).Should().Equal(futureBytes);
		}

		[Theory]
		[InlineData((byte)1)] // supported version written on Windows under another account/machine
		[InlineData((byte)99)] // container version from a newer CatCore
		public void PlaintextProtectorRecognizesContainerFramingAndPreservesFile(byte version)
		{
			// Platform-independent: simulates a CCRED container being loaded where only the plaintext
			// protector is available (non-Windows self-hosting), including on Windows.
			var foreignBytes = CreateContainer(version, 16);
			File.WriteAllBytes(CredentialsFilePath, foreignBytes);

			var provider = CreateProvider(new PlaintextCredentialsProtector());

			// The session starts with empty credentials...
			provider.Current.AccessToken.Should().BeNull();
			provider.Current.RefreshToken.Should().BeNull();

			// ...but the container must be preserved untouched instead of being overwritten with empty JSON.
			File.ReadAllBytes(CredentialsFilePath).Should().Equal(foreignBytes);
		}

		[Fact]
		public void PlaintextProtectorReturnsForeignOrCorruptForSupportedContainer()
		{
			var protector = new PlaintextCredentialsProtector();
			protector.TryUnprotect(CreateContainer(CredentialsContainer.CurrentVersion, 8), out var plaintext)
				.Should().Be(CredentialsUnprotectStatus.ForeignOrCorruptContainer);
			plaintext.Should().BeNull();

			protector.TryUnprotect(CreateContainer(99, 8), out plaintext)
				.Should().Be(CredentialsUnprotectStatus.UnknownContainerVersion);
			plaintext.Should().BeNull();

			// A truncated container header is still recognized as container framing rather than plaintext.
			var truncated = new byte[CredentialsContainer.Magic.Length];
			Buffer.BlockCopy(CredentialsContainer.Magic, 0, truncated, 0, CredentialsContainer.Magic.Length);
			protector.TryUnprotect(truncated, out plaintext)
				.Should().Be(CredentialsUnprotectStatus.ForeignOrCorruptContainer);
			plaintext.Should().BeNull();
		}

		[Fact]
		public void CorruptLegacyFileIsReplacedByProtectedEmptyFile()
		{
			if (!IsWindows)
			{
				return; // DPAPI is only available on Windows; the CI test job for CatCore runs on Windows.
			}

			File.WriteAllText(CredentialsFilePath, "this is not json at all");

			var provider = CreateProvider(new DpapiCredentialsProtector());

			provider.Current.AccessToken.Should().BeNull();

			// The corrupt file is replaced by a valid protected empty file.
			var storedBytes = File.ReadAllBytes(CredentialsFilePath);
			storedBytes.Length.Should().BeGreaterThanOrEqualTo(Magic.Length + 1);
			Encoding.ASCII.GetString(storedBytes, 0, Magic.Length).Should().Be("CCRED");
			storedBytes[Magic.Length].Should().Be(DpapiCredentialsProtector.ContainerVersion);
		}

		[Fact]
		public void FreshInstallWritesProtectedEmptyFile()
		{
			if (!IsWindows)
			{
				return; // DPAPI is only available on Windows; the CI test job for CatCore runs on Windows.
			}

			CreateProvider(new DpapiCredentialsProtector());

			// Even the empty placeholder file must never be plaintext.
			var storedBytes = File.ReadAllBytes(CredentialsFilePath);
			storedBytes.Length.Should().BeGreaterThanOrEqualTo(Magic.Length + 1);
			Encoding.ASCII.GetString(storedBytes, 0, Magic.Length).Should().Be("CCRED");
			storedBytes[Magic.Length].Should().Be(DpapiCredentialsProtector.ContainerVersion);
		}

		[Fact]
		public void ProtectFailureKeepsPreviousFileIntact()
		{
			// Platform-independent: a protector stub that refuses to protect anything.
			var legacyBytes = SerializeTestCredentials(new TestCredentials("dummy-access-token-3", "dummy-refresh-token-3"));
			File.WriteAllBytes(CredentialsFilePath, legacyBytes);

			var provider = CreateProvider(new FailingCredentialsProtector());

			// Migration could not protect the legacy file: the plaintext stays on disk for a retry next start...
			File.ReadAllBytes(CredentialsFilePath).Should().Equal(legacyBytes);

			// ...but the legacy content was still loaded into memory, so no re-login is required this session.
			provider.Current.AccessToken.Should().Be("dummy-access-token-3");

			// A failed store reports failure without touching the previous file.
			provider.TryUpdate(new TestCredentials("dummy-access-token-4", "dummy-refresh-token-4")).Should().BeFalse();
			File.ReadAllBytes(CredentialsFilePath).Should().Equal(legacyBytes);
		}

		[Fact]
		public void PlaintextProtectorKeepsLegacyFormatAndBehaviorUnchanged()
		{
			// Simulates the non-Windows self-hosting path: no encryption, legacy JSON format preserved.
			var legacyBytes = SerializeTestCredentials(new TestCredentials("dummy-access-token-5", "dummy-refresh-token-5"));
			File.WriteAllBytes(CredentialsFilePath, legacyBytes);

			var provider = CreateProvider(new PlaintextCredentialsProtector());

			provider.Current.AccessToken.Should().Be("dummy-access-token-5");

			// No migration happened; the file is still plaintext JSON.
			File.ReadAllBytes(CredentialsFilePath).Should().Equal(legacyBytes);

			provider.TryUpdate(new TestCredentials("dummy-access-token-6", "dummy-refresh-token-6")).Should().BeTrue();

			var updated = JsonSerializer.Deserialize<TestCredentials>(File.ReadAllBytes(CredentialsFilePath));
			updated!.AccessToken.Should().Be("dummy-access-token-6");
			updated.RefreshToken.Should().Be("dummy-refresh-token-6");
		}

		[Fact]
		public void FailedPersistenceLeavesPendingFlagAndCanBeRetried()
		{
			var protector = new FlakyCredentialsProtector();
			var provider = CreateProvider(protector);

			// The write of the newly rotated credentials fails (for example the disk is temporarily full).
			protector.FailNextProtect();
			provider.TryUpdate(new TestCredentials("dummy-access-token-7", "dummy-refresh-token-7")).Should().BeFalse();

			// The new credentials remain in memory, are flagged as not persisted, and the old file is intact.
			provider.Current.AccessToken.Should().Be("dummy-access-token-7");
			provider.HasPendingCredentials.Should().BeTrue();
			ReadStoredCredentials(protector)!.AccessToken.Should().BeNull();

			// An equal update while persistence is still failing must not falsely report success.
			protector.FailNextProtect();
			provider.TryUpdate(new TestCredentials("dummy-access-token-7", "dummy-refresh-token-7")).Should().BeFalse();
			provider.HasPendingCredentials.Should().BeTrue();

			// The retry helper persists the current in-memory credentials and clears the pending flag.
			provider.TryPersistPending().Should().BeTrue();
			provider.HasPendingCredentials.Should().BeFalse();

			// Calling the retry helper with nothing pending is a successful no-op.
			provider.TryPersistPending().Should().BeTrue();

			// A fresh provider now loads the retried credentials from disk.
			var reloaded = CreateProvider(new FlakyCredentialsProtector());
			reloaded.Current.AccessToken.Should().Be("dummy-access-token-7");
			reloaded.Current.RefreshToken.Should().Be("dummy-refresh-token-7");
			Directory.GetFiles(_dataPath, "*.tmp-*").Should().BeEmpty();
		}

		[Fact]
		public void EqualUpdateWhilePersistencePendingPersistsOrFailsInsteadOfFalseSuccess()
		{
			var protector = new FlakyCredentialsProtector();
			var provider = CreateProvider(protector);

			protector.FailNextProtect();
			provider.TryUpdate(new TestCredentials("dummy-access-token-8", "dummy-refresh-token-8")).Should().BeFalse();
			provider.HasPendingCredentials.Should().BeTrue();

			// Equal credentials while a write is pending trigger a real write attempt and report its outcome.
			provider.TryUpdate(new TestCredentials("dummy-access-token-8", "dummy-refresh-token-8")).Should().BeTrue();
			provider.HasPendingCredentials.Should().BeFalse();
			ReadStoredCredentials(protector)!.AccessToken.Should().Be("dummy-access-token-8");
		}

		[Fact]
		public void UnixCredentialsFileIsRestrictedToOwnerOnWriteAndLoad()
		{
			if (IsWindows)
			{
				return; // chmod-based hardening only applies on Unix-like platforms.
			}

			// Fresh write: the new credentials file must be owner read/write only (0600).
			var provider = CreateProvider(new PlaintextCredentialsProtector());
			provider.TryUpdate(new TestCredentials("unix-access-token", "unix-refresh-token")).Should().BeTrue();
			GetUnixPermissions(CredentialsFilePath).Should().Be("600");

			// Simulate a file created earlier with a permissive umask; loading must harden it.
			UnixChmod(CredentialsFilePath, 0x1B4 /* 0644 octal */).Should().Be(0);
			GetUnixPermissions(CredentialsFilePath).Should().Be("644");

			CreateProvider(new PlaintextCredentialsProtector());
			GetUnixPermissions(CredentialsFilePath).Should().Be("600");
		}

		[Fact]
		public void UnixCredentialsDataDirectoryIsRestrictedToOwnerBeforeTempFilesAreCreated()
		{
			if (IsWindows)
			{
				return; // chmod-based hardening only applies on Unix-like platforms.
			}

			// Simulate an existing data directory created with a permissive umask; loading must harden it.
			UnixChmod(_dataPath, 0x1ED /* 0755 octal */).Should().Be(0);
			GetUnixPermissions(_dataPath).Should().Be("755");

			var provider = CreateProvider(new PlaintextCredentialsProtector());
			GetUnixPermissions(_dataPath).Should().Be("700");

			// Storing must harden the directory again before writing temp files into it.
			UnixChmod(_dataPath, 0x1ED).Should().Be(0);
			provider.TryUpdate(new TestCredentials("unix-access-token-2", "unix-refresh-token-2")).Should().BeTrue();
			GetUnixPermissions(_dataPath).Should().Be("700");
			GetUnixPermissions(CredentialsFilePath).Should().Be("600");

			// A newly created data directory (for example after cleanup) is restricted as well.
			Directory.Delete(_dataPath, recursive: true);
			provider.TryUpdate(new TestCredentials("unix-access-token-3", "unix-refresh-token-3")).Should().BeTrue();
			GetUnixPermissions(_dataPath).Should().Be("700");
			GetUnixPermissions(CredentialsFilePath).Should().Be("600");
		}

		public void Dispose()
		{
			try
			{
				if (Directory.Exists(_dataPath))
				{
					Directory.Delete(_dataPath, recursive: true);
				}
			}
			catch (IOException)
			{
				// Best effort cleanup only.
			}
		}

		private sealed class FailingCredentialsProtector : ICredentialsProtector
		{
			public bool EncryptsAtRest => true;

			public CredentialsProtectStatus TryProtect(byte[] plaintext, out byte[]? protectedBytes)
			{
				protectedBytes = null;
				return CredentialsProtectStatus.Failure;
			}

			public CredentialsUnprotectStatus TryUnprotect(byte[] protectedBytes, out byte[]? plaintext)
			{
				plaintext = null;
				return CredentialsUnprotectStatus.NotCredentialsContainer;
			}
		}

		/// <summary>
		/// Plaintext-payload container protector that can be told to fail the next protect operation once,
		/// simulating a transient disk/persistence failure without depending on platform encryption.
		/// </summary>
		private sealed class FlakyCredentialsProtector : ICredentialsProtector
		{
			private bool _failNextProtect;

			public bool EncryptsAtRest => true;

			public void FailNextProtect() => _failNextProtect = true;

			public CredentialsProtectStatus TryProtect(byte[] plaintext, out byte[]? protectedBytes)
			{
				if (_failNextProtect)
				{
					_failNextProtect = false;
					protectedBytes = null;
					return CredentialsProtectStatus.Failure;
				}

				var container = new byte[CredentialsContainer.HeaderLength + plaintext.Length];
				Buffer.BlockCopy(CredentialsContainer.Magic, 0, container, 0, CredentialsContainer.Magic.Length);
				container[CredentialsContainer.Magic.Length] = CredentialsContainer.CurrentVersion;
				Buffer.BlockCopy(plaintext, 0, container, CredentialsContainer.HeaderLength, plaintext.Length);
				protectedBytes = container;
				return CredentialsProtectStatus.Success;
			}

			public CredentialsUnprotectStatus TryUnprotect(byte[] protectedBytes, out byte[]? plaintext)
			{
				plaintext = null;
				var identification = CredentialsContainer.Identify(protectedBytes);
				if (identification != CredentialsUnprotectStatus.Success)
				{
					return identification;
				}

				var payload = new byte[protectedBytes.Length - CredentialsContainer.HeaderLength];
				Buffer.BlockCopy(protectedBytes, CredentialsContainer.HeaderLength, payload, 0, payload.Length);
				plaintext = payload;
				return CredentialsUnprotectStatus.Success;
			}
		}

		private sealed class TestKittenPathProvider : IKittenPathProvider
		{
			public string DataPath { get; }

			public TestKittenPathProvider(string dataPath)
			{
				DataPath = dataPath;
			}
		}
	}

	internal sealed class TestCredentials : ICredentials, IEquatable<TestCredentials>
	{
		public string? AccessToken { get; }

		public string? RefreshToken { get; }

		public TestCredentials()
		{
		}

		[JsonConstructor]
		public TestCredentials(string? accessToken, string? refreshToken)
		{
			AccessToken = accessToken;
			RefreshToken = refreshToken;
		}

		public bool Equals(TestCredentials? other)
		{
			if (ReferenceEquals(null, other))
			{
				return false;
			}

			if (ReferenceEquals(this, other))
			{
				return true;
			}

			return AccessToken == other.AccessToken && RefreshToken == other.RefreshToken;
		}

		public override bool Equals(object? obj)
		{
			return ReferenceEquals(this, obj) || obj is TestCredentials other && Equals(other);
		}

		public override int GetHashCode()
		{
			unchecked
			{
				var hashCode = AccessToken != null ? AccessToken.GetHashCode() : 0;
				hashCode = (hashCode * 397) ^ (RefreshToken != null ? RefreshToken.GetHashCode() : 0);
				return hashCode;
			}
		}
	}

	internal sealed class TestCredentialsProvider : KittenCredentialsProvider<TestCredentials>
	{
		public TestCredentialsProvider(ILogger logger, IKittenPathProvider pathProvider, ICredentialsProtector protector)
			: base(logger, pathProvider, protector)
		{
		}

		protected override string ServiceType => "Test";

		public TestCredentials Current => Credentials;

		public bool HasPendingCredentials => HasPendingPersistence;

		public bool TryUpdate(TestCredentials credentials) => UpdateCredentials(credentials);

		public bool TryPersistPending() => TryPersistPendingCredentials();
	}
}
