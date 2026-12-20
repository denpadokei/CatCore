using System;
using System.Threading.Tasks;
using CatCore.Models.Credentials;
using CatCore.Models.Twitch.OAuth;

namespace CatCore.Services.Twitch.Interfaces
{
	internal interface ITwitchAuthService
	{
		string? AccessToken { get; }
		bool HasTokens { get; }
		bool TokenIsValid { get; }
		bool TokenIsUsable { get; }

		AuthenticationStatus Status { get; }
		event Action? OnCredentialsChanged;
		event Action<AuthenticationStatus>? OnAuthenticationStatusChanged;

		/// <summary>
		/// Information about an in-progress local device code authorization, or <c>null</c>
		/// when no such authorization is pending.
		/// </summary>
		TwitchDeviceAuthorizationInfo? PendingDeviceAuthorization { get; }

		/// <summary>
		/// Reason why the most recent local authorization did not complete, or <c>null</c>.
		/// </summary>
		string? LocalAuthorizationError { get; }

		void Initialize();
		ValidationResponse? FetchLoggedInUserInfo();
		Task<ValidationResponse?> FetchLoggedInUserInfoWithRefresh();
		Task<TwitchAuthStateSnapshot> FetchStateSnapshot();

		string AuthorizationUrl(string redirectUrl);
		Task<string?> GetLoginUrl(string redirectUrl);
		bool ReportAuthorizationErrorForPendingState(string? state, string? message);
		Task<string?> GetTokensByAuthorizationCode(string authorizationCode, string redirectUrl, string? state);
		Task<ValidationResponse?> ValidateAccessToken(TwitchCredentials credentials, bool resetDataOnFailure = true);
		Task<bool> RefreshTokens(bool force = false);
		Task<bool> RevokeTokens();
	}

	/// <summary>
	/// Consistent snapshot of the Twitch authorization state exposed by the local portal.
	/// </summary>
	internal readonly struct TwitchAuthStateSnapshot
	{
		public bool TokenIsValid { get; }
		public bool TokenIsUsable { get; }
		public ValidationResponse? LoggedInUser { get; }
		public TwitchDeviceAuthorizationInfo? PendingDeviceAuthorization { get; }
		public string? LocalAuthorizationError { get; }

		public TwitchAuthStateSnapshot(bool tokenIsValid, bool tokenIsUsable, ValidationResponse? loggedInUser, TwitchDeviceAuthorizationInfo? pendingDeviceAuthorization, string? localAuthorizationError)
		{
			TokenIsValid = tokenIsValid;
			TokenIsUsable = tokenIsUsable;
			LoggedInUser = loggedInUser;
			PendingDeviceAuthorization = pendingDeviceAuthorization;
			LocalAuthorizationError = localAuthorizationError;
		}

		public TwitchAuthStateSnapshot(bool tokenIsValid, ValidationResponse? loggedInUser, TwitchDeviceAuthorizationInfo? pendingDeviceAuthorization, string? localAuthorizationError)
			: this(tokenIsValid, tokenIsValid, loggedInUser, pendingDeviceAuthorization, localAuthorizationError)
		{
		}
	}
}
