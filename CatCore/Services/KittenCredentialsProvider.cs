using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using CatCore.Models.Credentials;
using CatCore.Services.Credentials;
using CatCore.Services.Interfaces;
using Serilog;

namespace CatCore.Services
{
	internal abstract class KittenCredentialsProvider<T> where T : class, ICredentials, IEquatable<T>, new()
	{
		private readonly SemaphoreSlim _locker = new(1, 1);

		private readonly ILogger _logger;
		private readonly IKittenPathProvider _pathProvider;
		private readonly ICredentialsProtector _credentialsProtector;

		private readonly JsonSerializerOptions _jsonSerializerOptions;

		private readonly string _credentialsFilePath;

		private string? _credentialsFileName;
		private string CredentialsFilename => _credentialsFileName ??= $"{nameof(CatCore)}Credentials - {ServiceType}.json";

		protected abstract string ServiceType { get; }

		protected T Credentials { get; private set; } = null!;

		/// <summary>
		/// Set when <see cref="Credentials"/> holds credentials that were updated in memory but could not be
		/// persisted to disk yet. Either <see cref="UpdateCredentials"/> or
		/// <see cref="TryPersistPendingCredentials"/> clears it after a successful <see cref="Store"/>.
		/// </summary>
		private bool _hasPendingPersistence;

		/// <summary>
		/// Indicates whether the in-memory credentials have not been persisted to disk after a failed write.
		/// </summary>
		protected bool HasPendingPersistence => _hasPendingPersistence;

		public event Action? OnCredentialsChanged;

		protected KittenCredentialsProvider(ILogger logger, IKittenPathProvider pathProvider, ICredentialsProtector credentialsProtector)
		{
			_logger = logger;
			_pathProvider = pathProvider;
			_credentialsProtector = credentialsProtector;

			_jsonSerializerOptions = new JsonSerializerOptions { WriteIndented = true };

			_credentialsFilePath = Path.Combine(pathProvider.DataPath, CredentialsFilename);

			if (!_credentialsProtector.EncryptsAtRest)
			{
				_logger.Warning(
					"Credentials for service {ServiceType} are stored without encryption because no platform-native protection is available on this platform; "
					+ "consider restricting access to the data directory to your own user account", ServiceType);
			}

			// Initializing internally
			Load();
		}

		private bool Store()
		{
			return StoreCore(onlyIfPending: false);
		}

		private bool StoreCore(bool onlyIfPending)
		{
			try
			{
				_locker.Wait();

				if (onlyIfPending && !_hasPendingPersistence)
				{
					return true;
				}

				return PersistUnderLock();
			}
			catch (Exception e)
			{
				_logger.Error(e, "An error occurred while trying to store the config for service {ServiceType}", ServiceType);
				return false;
			}
			finally
			{
				_locker.Release();
			}
		}

		private bool PersistUnderLock()
		{
			_logger.Information("Storing credentials for service {ServiceType}", ServiceType);

			EnsureDataDirectory();

			WriteToDiskNoSafeGuards(Credentials);
			_hasPendingPersistence = false;

			try
			{
				OnCredentialsChanged?.Invoke();
			}
			catch (Exception e)
			{
				// A failing subscriber must not make a successful disk write look like a
				// persistence failure.
				_logger.Error(e, "A subscriber of OnCredentialsChanged for service {ServiceType} threw", ServiceType);
			}

			return true;
		}

		/// <summary>
		/// Updates the in-memory credentials and persists them when they changed. Returns
		/// <c>false</c> when persistence failed, so callers can avoid treating a refresh as
		/// successful when the rotated token pair only exists in memory.
		/// </summary>
		protected bool UpdateCredentials(T credentials)
		{
			var changed = !credentials.Equals(Credentials);
			if (changed)
			{
				Credentials = credentials;
				// Mark the updated credentials as pending before attempting the write: if Store() fails the
				// flag stays set so TryPersistPendingCredentials() (or an equal UpdateCredentials call) can
				// retry persisting the in-memory credentials later.
				_hasPendingPersistence = true;
			}
			else if (!_hasPendingPersistence)
			{
				return true;
			}

			// Persist both when the credentials changed and when they equal the in-memory credentials but a
			// previous persistence attempt failed; reporting success in the latter case would lose them on restart.
			return Store();
		}

		/// <summary>
		/// Retries persisting the current in-memory credentials when a previous <see cref="UpdateCredentials"/>
		/// updated them but failed to write them to disk. Returns <c>true</c> when there is nothing pending or
		/// when the write now succeeded, and <c>false</c> when persisting still fails.
		/// </summary>
		protected bool TryPersistPendingCredentials()
		{
			return StoreCore(onlyIfPending: true);
		}

		private void Load()
		{
			try
			{
				_locker.Wait();

				_logger.Information("Loading credentials for service {ServiceType}", ServiceType);

				EnsureDataDirectory();

				if (!File.Exists(_credentialsFilePath))
				{
					WriteToDiskNoSafeGuards(Credentials = new T());
					return;
				}

				// An existing file may have been created with a permissive umask by an older build.
				RestrictFilePermissionsBestEffort(_credentialsFilePath);

				var fileBytes = File.ReadAllBytes(_credentialsFilePath);

				switch (_credentialsProtector.TryUnprotect(fileBytes, out var jsonBytes, out var unprotectException))
				{
					case CredentialsUnprotectStatus.Success:
					{
						if (jsonBytes != null && TryDeserializeCredentials(jsonBytes, out var credentials))
						{
							Credentials = credentials!;
							return;
						}

						// The container was unprotected, but its payload is no longer valid JSON. There are no
						// recoverable credentials left in it, so replace it with a fresh protected empty file.
						_logger.Warning(
							"The credentials container for service {ServiceType} at {CredentialsFilePath} was unprotected but did not contain a valid credentials payload; "
							+ "the file will be replaced with a fresh empty container and a new login may be required", ServiceType, _credentialsFilePath);
						WriteToDiskNoSafeGuards(Credentials = new T());
						return;
					}

					case CredentialsUnprotectStatus.ForeignOrCorruptContainer:
					{
						LogError(
							unprotectException,
							"The stored credentials for service {ServiceType} at {CredentialsFilePath} look like a CatCore credentials container but could not be unprotected, "
							+ "most likely because they were written under a different Windows account or on a different machine, or because they were written with a protection facility "
							+ "not available on this platform; the file was left untouched and a new login will be required", ServiceType, _credentialsFilePath);
						Credentials = new T();
						return;
					}

					case CredentialsUnprotectStatus.UnknownContainerVersion:
					{
						_logger.Error(
							"The stored credentials for service {ServiceType} at {CredentialsFilePath} were written by a newer version of CatCore and cannot be read by this version; "
							+ "the file was left untouched and a new login will be required", ServiceType, _credentialsFilePath);
						Credentials = new T();
						return;
					}

					default: // CredentialsUnprotectStatus.NotCredentialsContainer
					{
						if (TryDeserializeCredentials(fileBytes, out var legacyCredentials))
						{
							// A legacy plaintext JSON file from before protected storage. The user must not have
							// to re-login, so migrate it in place before anything else can overwrite it.
							Credentials = legacyCredentials!;
							MigrateLegacyPlaintextFile(fileBytes);
							return;
						}

						// A file that is neither a container nor valid JSON is corrupt; there are no recoverable
						// credentials in it, so replace it with a fresh protected empty file, like before.
						_logger.Warning(
							"The stored credentials file for service {ServiceType} at {CredentialsFilePath} is neither a recognized credentials container nor valid JSON; "
							+ "the corrupt file will be replaced with a fresh empty container", ServiceType, _credentialsFilePath);
						WriteToDiskNoSafeGuards(Credentials = new T());
						return;
					}
				}
			}
			catch (Exception e)
			{
				_logger.Error(e, "An error occurred while trying to load the config for service {ServiceType}", ServiceType);

				// Deliberately do not write anything to disk here: the on-disk file may be perfectly fine (for
				// example while another process is atomically replacing it), and wiping it would destroy
				// whatever is stored in it. Start the session with empty credentials instead.
				Credentials = new T();
			}
			finally
			{
				_locker.Release();
			}
		}

		/// <summary>
		/// Migrates a legacy plaintext credentials file to the protected container format in place. The exact
		/// original bytes are preserved inside the container and an unprotect roundtrip is verified before the
		/// plaintext file is replaced; on any failure the plaintext file is left untouched and the migration is
		/// retried on the next start.
		/// </summary>
		private void MigrateLegacyPlaintextFile(byte[] legacyFileBytes)
		{
			if (!_credentialsProtector.EncryptsAtRest)
			{
				// Nothing to migrate to: the plaintext protector intentionally keeps the legacy format.
				return;
			}

			if (_credentialsProtector.TryProtect(legacyFileBytes, out var protectedBytes, out var protectException) != CredentialsProtectStatus.Success || protectedBytes == null)
			{
				LogError(
					protectException,
					"Failed to protect the legacy plaintext credentials for service {ServiceType}; the plaintext file was left untouched and the migration will be retried on the next start",
					ServiceType);
				return;
			}

			if (_credentialsProtector.TryUnprotect(protectedBytes, out var roundtripBytes, out var unprotectException) != CredentialsUnprotectStatus.Success
				|| roundtripBytes == null
				|| !BytesEqual(roundtripBytes, legacyFileBytes))
			{
				LogError(
					unprotectException,
					"The protected container for the legacy credentials of service {ServiceType} could not be verified; the plaintext file was left untouched and the migration will be retried on the next start",
					ServiceType);
				return;
			}

			try
			{
				WriteProtectedBytesAtomically(protectedBytes);
				_logger.Information("Migrated the stored credentials for service {ServiceType} from the legacy plaintext format to the protected container format", ServiceType);
			}
			catch (Exception e)
			{
				_logger.Error(e, "Failed to replace the legacy plaintext credentials file for service {ServiceType}; it was left untouched and the migration will be retried on the next start", ServiceType);
			}
		}

		private bool TryDeserializeCredentials(byte[] jsonBytes, out T? credentials)
		{
			try
			{
				credentials = JsonSerializer.Deserialize<T>(jsonBytes, _jsonSerializerOptions);
				return credentials != null;
			}
			catch (JsonException)
			{
				credentials = null;
				return false;
			}
		}

		private void WriteToDiskNoSafeGuards(T credentials)
		{
			var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(credentials, _jsonSerializerOptions);
			if (_credentialsProtector.TryProtect(jsonBytes, out var protectedBytes, out var protectException) != CredentialsProtectStatus.Success || protectedBytes == null)
			{
				// Preserve the original protector exception as the inner exception so the store error logged by
				// StoreCore still carries the root cause for operators.
				throw new InvalidOperationException($"Failed to protect the credentials for service {ServiceType} before writing them to disk", protectException);
			}

			WriteProtectedBytesAtomically(protectedBytes);
		}

		/// <summary>
		/// Writes the at-rest bytes to a temporary file in the credentials directory, flushes it to disk and
		/// atomically replaces the credentials file, so an interrupted write cannot truncate or corrupt the
		/// previous file. The temporary file is cleaned up on failure and the previous file stays intact.
		/// </summary>
		private void WriteProtectedBytesAtomically(byte[] protectedBytes)
		{
			var temporaryFilePath = $"{_credentialsFilePath}.tmp-{Guid.NewGuid():N}";
			try
			{
				using (var fileStream = new FileStream(temporaryFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
					fileStream.Write(protectedBytes, 0, protectedBytes.Length);
					fileStream.Flush(true);
				}

				// Restrict the temp file before it becomes visible as the credentials file.
				RestrictFilePermissionsBestEffort(temporaryFilePath);

				if (File.Exists(_credentialsFilePath))
				{
					File.Replace(temporaryFilePath, _credentialsFilePath, null);
				}
				else
				{
					File.Move(temporaryFilePath, _credentialsFilePath);
				}

				// Re-apply on the final path so the credentials file is owner-only even if the platform's
				// replace operation preserved the previous file's permissions.
				RestrictFilePermissionsBestEffort(_credentialsFilePath);
			}
			catch
			{
				TryDeleteFileBestEffort(temporaryFilePath);
				throw;
			}
		}

		private void EnsureDataDirectory()
		{
			if (!Directory.Exists(_pathProvider.DataPath))
			{
				Directory.CreateDirectory(_pathProvider.DataPath);
			}

			// Restrict the data directory before any temporary file is created inside it, so the window
			// between creating a temp file and chmodding that file to 0600 is not exposed to other local users.
			RestrictDirectoryPermissionsBestEffort(_pathProvider.DataPath);
		}

		private void RestrictDirectoryPermissionsBestEffort(string directoryPath)
		{
			if (CredentialsFilePermissions.TryRestrictDirectoryToOwner(directoryPath, out var errorMessage))
			{
				return;
			}

			_logger.Warning(
				"Failed to restrict the credentials data directory for service {ServiceType} at {DataPath} to the current user: {Error}",
				ServiceType, directoryPath, errorMessage);
		}

		private void RestrictFilePermissionsBestEffort(string filePath)
		{
			if (CredentialsFilePermissions.TryRestrictToOwner(filePath, out var errorMessage))
			{
				return;
			}

			_logger.Warning(
				"Failed to restrict the credentials file for service {ServiceType} at {CredentialsFilePath} to the current user: {Error}",
				ServiceType, filePath, errorMessage);
		}

		private void LogError(Exception? exception, string messageTemplate, params object[] propertyValues)
		{
			if (exception == null)
			{
				_logger.Error(messageTemplate, propertyValues);
			}
			else
			{
				_logger.Error(exception, messageTemplate, propertyValues);
			}
		}

		private static bool BytesEqual(byte[] left, byte[] right)
		{
			if (left.Length != right.Length)
			{
				return false;
			}

			for (var i = 0; i < left.Length; i++)
			{
				if (left[i] != right[i])
				{
					return false;
				}
			}

			return true;
		}

		private void TryDeleteFileBestEffort(string filePath)
		{
			try
			{
				if (File.Exists(filePath))
				{
					File.Delete(filePath);
				}
			}
			catch (Exception e)
			{
				_logger.Debug(e, "Failed to clean up the temporary credentials file {TemporaryFilePath}", filePath);
			}
		}
	}
}
