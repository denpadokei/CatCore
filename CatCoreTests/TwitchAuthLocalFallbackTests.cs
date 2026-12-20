using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CatCore;
using CatCore.Models.Api.Requests;
using CatCore.Models.Api.Responses;
using CatCore.Models.Config;
using CatCore.Models.Credentials;
using CatCore.Models.Twitch.OAuth;
using CatCore.Services;
using CatCore.Services.Credentials;
using CatCore.Services.Interfaces;
using CatCore.Services.Twitch;
using FluentAssertions;
using Serilog;
using Xunit;

namespace CatCoreTests
{
	/// <summary>
	/// Tests for the local authorization fallback that keeps CatCore usable when the CatCore auth
	/// back-end is unreachable. The fallback uses Twitch's device code grant flow, which is a
	/// public client flow and must not send a client secret anywhere.
	/// </summary>
	public class TwitchAuthLocalFallbackTests : IDisposable
	{
		private const string AUTH_BACKEND_HOST = "catcore.test";
		private const string DEVICE_VERIFICATION_URI = "https://www.twitch.tv/activate?public=true&device-code=ABCD1234";

		private static readonly string[] RequiredScopes =
		{
			"bits:read",
			"chat:edit",
			"chat:read",
			"user:read:chat",
			"user:write:chat",
			"user:bot",
			"channel:bot",
			"channel:manage:broadcast",
			"channel:manage:polls",
			"channel:manage:predictions",
			"channel:manage:raids",
			"channel:manage:redemptions",
			"channel:moderate",
			"channel:read:ads",
			"channel:read:chat_settings",
			"channel:read:subscriptions",
			"moderator:manage:announcements",
			"moderator:manage:banned_users",
			"moderator:manage:chat_messages",
			"moderator:manage:chat_settings",
			"moderator:read:chat_settings",
			"moderator:read:followers",
			"user:manage:chat_color",
			"user:read:follows"
		};

		private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "CatCoreTests-" + Guid.NewGuid().ToString("N"));
		private readonly List<TwitchAuthService> _createdAuthServices = new();

		[Fact]
		public void StateDtoExposesTheLocalAuthorizationContractUsedByThePortal()
		{
			var dto = new TwitchStateResponseDto(false, null, null, new TwitchConfig(),
				new TwitchDeviceAuthorizationInfo("ABCD1234", DEVICE_VERIFICATION_URI, DateTimeOffset.Now.AddMinutes(10)));

			using var document = JsonDocument.Parse(JsonSerializer.Serialize(dto));
			var root = document.RootElement;

			root.GetProperty("LocalAuthorizationPending").GetBoolean().Should().BeTrue();
			root.GetProperty("LocalAuthorizationUserCode").GetString().Should().Be("ABCD1234");
			root.GetProperty("LocalAuthorizationVerificationUri").GetString().Should().Be(DEVICE_VERIFICATION_URI);
			root.TryGetProperty("LocalAuthorizationExpiresAt", out _).Should().BeTrue();
			root.GetProperty("ChannelDataAvailable").GetBoolean().Should().BeTrue();
			root.GetProperty("SessionValidationPending").GetBoolean().Should().BeFalse();
		}

		[Fact]
		public void StateDtosRoundTripChannelDataAvailable()
		{
			var unavailableDto = new TwitchStateResponseDto(false, null, null, new TwitchConfig(), channelDataAvailable: false);
			using (var document = JsonDocument.Parse(JsonSerializer.Serialize(unavailableDto)))
			{
				document.RootElement.GetProperty("ChannelDataAvailable").GetBoolean().Should().BeFalse();
				document.RootElement.GetProperty("SessionValidationPending").GetBoolean().Should().BeFalse();
			}

			var validationPendingDto = new TwitchStateResponseDto(false, null, null, new TwitchConfig(), sessionValidationPending: true);
			using (var document = JsonDocument.Parse(JsonSerializer.Serialize(validationPendingDto)))
			{
				document.RootElement.GetProperty("SessionValidationPending").GetBoolean().Should().BeTrue();
			}

			var updateResponse = new TwitchStateUpdateResponseDto(false);
			using (var document = JsonDocument.Parse(JsonSerializer.Serialize(updateResponse)))
			{
				document.RootElement.GetProperty("ChannelDataUpdated").GetBoolean().Should().BeFalse();
			}

			var request = JsonSerializer.Deserialize<TwitchStateRequestDto>(
				"{\"SelfEnabled\":true,\"AdditionalChannelsData\":{},\"ParseBttvEmotes\":false,\"ParseFfzEmotes\":false,\"ParseTwitchEmotes\":false,\"ParseCheermotes\":false,\"ChannelDataAvailable\":false}");
			request.ChannelDataAvailable.Should().BeFalse();

			var legacyRequest = JsonSerializer.Deserialize<TwitchStateRequestDto>(
				"{\"SelfEnabled\":false,\"AdditionalChannelsData\":{},\"ParseBttvEmotes\":false,\"ParseFfzEmotes\":false,\"ParseTwitchEmotes\":false,\"ParseCheermotes\":false}");
			legacyRequest.ChannelDataAvailable.Should().BeNull();
		}

		[Fact]
		public async Task GetLoginUrlFallsBackToTheLocalDeviceCodeFlowWhenTheAuthBackendIsUnreachable()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson());
				}

				return JsonResponse("{}");
			});
			var authService = CreateAuthService(handler);

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");

				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);
				authService.PendingDeviceAuthorization.Should().NotBeNull();
				authService.PendingDeviceAuthorization!.Value.UserCode.Should().Be("ABCD1234");
				authService.PendingDeviceAuthorization!.Value.VerificationUri.Should().Be(DEVICE_VERIFICATION_URI);

				handler.Requests.Should().Contain(request => request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal));
				handler.Requests.Should().NotContain(request => request.RequestUri!.AbsoluteUri.Contains("client_secret", StringComparison.Ordinal));
				handler.RequestBodies.Should().NotContain(body => body.Contains("client_secret", StringComparison.Ordinal));
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task GetLoginUrlUsesTheAuthorizationCodeFlowWhenTheAuthBackendIsReachable()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					// The probe calls the authorize endpoint without parameters, which the function
					// answers with a 400. That still proves the back-end is reachable.
					return new HttpResponseMessage(HttpStatusCode.BadRequest);
				}

				throw new InvalidOperationException("The local device code flow must not start when the back-end is reachable");
			});
			var authService = CreateAuthService(handler);

			var loginUrl = await authService.GetLoginUrl("https://localhost/callback");

			loginUrl.Should().StartWith("https://id.twitch.tv/oauth2/authorize");
			loginUrl.Should().Contain("response_type=code");
			loginUrl.Should().Contain("client_id=test-client-id");
			authService.PendingDeviceAuthorization.Should().BeNull();

			handler.Requests.Single(request => IsAuthBackendRequest(request)).RequestUri!.AbsolutePath.Should().Be("/auth/api/twitch/authorize");
		}

		[Fact]
		public async Task AuthorizationCodeExchangeFallsBackToTheLocalDeviceCodeFlowWhenTheAuthBackendIsUnreachable()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson());
				}

				return JsonResponse("{}");
			});
			var authService = CreateAuthService(handler);

			try
			{
				var authorizationUrl = authService.AuthorizationUrl("https://localhost/api/twitch/authcode_callback");
				var state = ExtractState(authorizationUrl);
				var redirectUri = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/api/twitch/authcode_callback", state);

				redirectUri.Should().Be(DEVICE_VERIFICATION_URI);
				authService.PendingDeviceAuthorization.Should().NotBeNull();
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task ARejectedCallbackDoesNotConsumeThePendingAuthorizationState()
		{
			var backendRequestCount = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					backendRequestCount++;
					return JsonResponse(TokenJson("backend-access", "backend-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var state = ExtractState(authorizationUrl);

			var mismatchedStateResult = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state + "0");
			var missingStateResult = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", null);

			mismatchedStateResult.Should().BeNull();
			missingStateResult.Should().BeNull();
			backendRequestCount.Should().Be(0);

			// The forged callbacks must not invalidate the login the user actually started.
			var validResult = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state);
			validResult.Should().BeNull();
			backendRequestCount.Should().Be(1);
			authService.AccessToken.Should().Be("backend-access");
		}

		[Fact]
		public async Task AuthorizationCallbackAcceptsTheMatchingStateAndUsesAFormBody()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse(TokenJson("backend-access", "backend-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return JsonResponse("{}");
			});
			var authService = CreateAuthService(handler);

			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var state = ExtractState(authorizationUrl);

			var redirectUri = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state);

			redirectUri.Should().BeNull();
			authService.AccessToken.Should().Be("backend-access");

			var backendRequest = handler.Requests.Single(request => IsAuthBackendRequest(request));
			backendRequest.RequestUri!.AbsolutePath.Should().Be("/auth/api/twitch/authorize");
			backendRequest.RequestUri.Query.Should().NotContain("code=");

			var backendRequestBody = handler.RequestBodies[handler.Requests.IndexOf(backendRequest)];
			backendRequestBody.Should().Contain("code=code-1");
			backendRequestBody.Should().Contain("redirect_uri=https%3A%2F%2Flocalhost%2Fcallback");
		}

		[Fact]
		public async Task BackendRefreshUsesAFormBodyAndNeverPutsTheRefreshTokenInTheUrl()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse(TokenJson("backend-access", "backend-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeTrue();
			authService.AccessToken.Should().Be("backend-access");

			var backendRequest = handler.Requests.Single(request => IsAuthBackendRequest(request));
			backendRequest.RequestUri!.AbsolutePath.Should().Be("/auth/api/twitch/refresh");
			backendRequest.RequestUri.Query.Should().BeEmpty();

			var backendRequestBody = handler.RequestBodies[handler.Requests.IndexOf(backendRequest)];
			backendRequestBody.Should().Contain("refresh_token=old-refresh");
			backendRequestBody.Should().NotContain("client_secret");

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("backend-refresh");
			storedCredentials.TokenSource.Should().Be(TwitchTokenSources.AuthBackend);
		}

		[Fact]
		public async Task BackendRefreshRetriesTransientTransportErrors()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var backendRefreshAttempts = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					backendRefreshAttempts++;
					if (backendRefreshAttempts == 1)
					{
						throw new HttpRequestException("transient transport error");
					}

					return JsonResponse(TokenJson("backend-access", "backend-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeTrue();
			backendRefreshAttempts.Should().Be(2);
			authService.AccessToken.Should().Be("backend-access");
		}

		[Fact]
		public async Task RevokeTokensUsesAFormBodyAndNeverPutsTheTokenInTheUrl()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
				request.RequestUri!.AbsolutePath.EndsWith("/revoke", StringComparison.Ordinal)
					? new HttpResponseMessage(HttpStatusCode.OK)
					: new HttpResponseMessage(HttpStatusCode.OK));
			var authService = CreateAuthService(handler);

			var revoked = await authService.RevokeTokens();

			revoked.Should().BeTrue();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);

			var revokeRequest = handler.Requests.Single(request => request.RequestUri!.AbsolutePath.EndsWith("/revoke", StringComparison.Ordinal));
			revokeRequest.RequestUri!.Query.Should().BeEmpty();

			var revokeRequestBody = handler.RequestBodies[handler.Requests.IndexOf(revokeRequest)];
			revokeRequestBody.Should().Contain("client_id=test-client-id");
			revokeRequestBody.Should().Contain("token=old-refresh");
			revokeRequestBody.Should().NotContain("client_secret");
		}

		[Theory]
		[InlineData("https://evil.example/activate?public=true&device-code=ABCD1234")]
		[InlineData("javascript:alert(1)")]
		public async Task DeviceAuthorizationFallsBackToTheOfficialActivationUriForAnUntrustedVerificationUri(string verificationUri)
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson(verificationUri));
				}

				return JsonResponse("{}");
			});
			var authService = CreateAuthService(handler);

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");

				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);
				authService.PendingDeviceAuthorization.Should().NotBeNull();
				authService.PendingDeviceAuthorization!.Value.VerificationUri.Should().Be(DEVICE_VERIFICATION_URI);
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task AFailedValidationAfterRefreshKeepsTheRotatedTokens()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					// A temporary Twitch error must not wipe the freshly rotated pair.
					return JsonResponse("{\"status\":503,\"message\":\"service unavailable\"}", HttpStatusCode.ServiceUnavailable);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeTrue();
			authService.HasTokens.Should().BeTrue();
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public async Task AnIncompleteTokenResponseDoesNotOverwriteExistingCredentials()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse("{}");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse("{\"status\":400,\"message\":\"invalid client\"}", HttpStatusCode.BadRequest);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.HasTokens.Should().BeTrue();

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("old-access");
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public async Task ABackendRejectionOfTheAuthorizationCodeDoesNotStartTheDeviceFlow()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return new HttpResponseMessage(HttpStatusCode.BadRequest);
				}

				throw new InvalidOperationException("The device flow must not start after a permanent rejection");
			});
			var authService = CreateAuthService(handler);

			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var state = ExtractState(authorizationUrl);

			var redirectUri = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state);

			redirectUri.Should().BeNull();
			authService.PendingDeviceAuthorization.Should().BeNull();
		}

		[Fact]
		public async Task APermanentRefreshRejectionMarksReauthorizationRequired()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return new HttpResponseMessage(HttpStatusCode.Unauthorized);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.HasTokens.Should().BeTrue();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);

			// A rejected refresh must not destroy the only stored token pair.
			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public async Task ABackendNotFoundDoesNotDiscardValidCredentials()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					// A missing route is an infrastructure problem, not a rejected refresh token.
					return new HttpResponseMessage(HttpStatusCode.NotFound);
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse("{\"status\":400,\"message\":\"invalid client\"}", HttpStatusCode.BadRequest);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.HasTokens.Should().BeTrue();
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public async Task DeviceCodePollingRetriesTransientFailures()
		{
			var tokenRequestCount = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson());
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenRequestCount++;
					if (tokenRequestCount == 1)
					{
						throw new HttpRequestException("Transient network failure");
					}

					return JsonResponse(TokenJson("device-access", "device-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");
				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);

				var timeout = DateTimeOffset.Now.AddSeconds(20);
				while (!authService.HasTokens && DateTimeOffset.Now < timeout)
				{
					await Task.Delay(100);
				}

				authService.HasTokens.Should().BeTrue();
				authService.AccessToken.Should().Be("device-access");
				tokenRequestCount.Should().BeGreaterThan(1);
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task RefreshTokensUsesTheLocalEndpointForLocallyObtainedTokensAndNeverSendsAClientSecret()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new InvalidOperationException("A locally obtained token must be refreshed locally, not through the auth back-end");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeTrue();
			authService.AccessToken.Should().Be("new-access");
			handler.Requests.Should().NotContain(request => IsAuthBackendRequest(request));

			var tokenRequest = handler.Requests.Single(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal));
			var tokenRequestBody = handler.RequestBodies[handler.Requests.IndexOf(tokenRequest)];
			tokenRequestBody.Should().Contain("grant_type=refresh_token");
			tokenRequestBody.Should().Contain("client_id=test-client-id");
			tokenRequestBody.Should().Contain("refresh_token=old-refresh");
			tokenRequestBody.Should().NotContain("client_secret");

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("new-refresh");
			storedCredentials.TokenSource.Should().Be(TwitchTokenSources.LocalDeviceCode);
		}

		[Fact]
		public async Task RefreshTokensFallsBackToALocalRefreshWhenTheAuthBackendIsUnreachable()
		{
			// Tokens obtained by an older CatCore version have no token source, so CatCore first
			// tries the auth back-end and must then fall back to a local, secret-less refresh.
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), null);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeTrue();
			authService.AccessToken.Should().Be("new-access");

			var backendRequest = handler.Requests.First(request => IsAuthBackendRequest(request));
			backendRequest.RequestUri!.AbsolutePath.Should().Be("/auth/api/twitch/refresh");
			backendRequest.RequestUri.Query.Should().BeEmpty();
			handler.RequestBodies[handler.Requests.IndexOf(backendRequest)].Should().Contain("refresh_token=old-refresh");

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("new-refresh");
			storedCredentials.TokenSource.Should().Be(TwitchTokenSources.LocalDeviceCode);
		}

		[Fact]
		public async Task RefreshTokensKeepsTheStoredCredentialsWhenBothTheBackendAndTheLocalRefreshFail()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), null);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					// A confidential client refresh token cannot be rotated without the client secret.
					return JsonResponse("{\"status\":400,\"message\":\"invalid client\"}", HttpStatusCode.BadRequest);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.HasTokens.Should().BeTrue();
			authService.AccessToken.Should().Be("old-access");

			// A failed refresh must never discard a still usable refresh token; the auth back-end
			// may be reachable again before the token expires.
			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public async Task DeviceCodePollingObtainsAndStoresTokensWithoutAClientSecret()
		{
			var tokenRequestCount = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson());
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenRequestCount++;
					return tokenRequestCount == 1
						? JsonResponse("{\"status\":400,\"message\":\"authorization_pending\"}", HttpStatusCode.BadRequest)
						: JsonResponse(TokenJson("device-access", "device-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");
				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);

				var timeout = DateTimeOffset.Now.AddSeconds(15);
				while (!authService.HasTokens && DateTimeOffset.Now < timeout)
				{
					await Task.Delay(100);
				}

				authService.HasTokens.Should().BeTrue();
				authService.AccessToken.Should().Be("device-access");
				authService.PendingDeviceAuthorization.Should().BeNull();

				var storedCredentials = LoadStoredCredentials();
				storedCredentials.RefreshToken.Should().Be("device-refresh");
				storedCredentials.TokenSource.Should().Be(TwitchTokenSources.LocalDeviceCode);

				handler.RequestBodies.Should().NotContain(body => body.Contains("client_secret", StringComparison.Ordinal));
				tokenRequestCount.Should().BeGreaterThan(1);
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task DeviceLoginClearsPendingBeforeValidationAndStateDoesNotExposeIncompleteLogin()
		{
			using var validateStarted = new ManualResetEventSlim(false);
			using var releaseValidate = new ManualResetEventSlim(false);
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson());
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse(TokenJson("device-access", "device-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					validateStarted.Set();
					releaseValidate.Wait(TimeSpan.FromSeconds(10));
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");
				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);
				validateStarted.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

				// The pending authorization is cleared before validation completes.
				authService.PendingDeviceAuthorization.Should().BeNull();
				authService.HasTokens.Should().BeTrue();

				// A cached-only snapshot taken while validation holds the update lock is marked pending.
				var cachedSnapshot = authService.FetchCachedStateSnapshot();
				cachedSnapshot.ValidationPending.Should().BeTrue();
				cachedSnapshot.TokenIsUsable.Should().BeTrue();
				cachedSnapshot.LoggedInUser.Should().BeNull();

				var snapshotTask = authService.FetchStateSnapshot();
				await Task.Delay(100);
				snapshotTask.IsCompleted.Should().BeFalse("state must wait for the in-flight validation before exposing the completed login");

				releaseValidate.Set();
				var snapshot = await snapshotTask;
				snapshot.PendingDeviceAuthorization.Should().BeNull();
				snapshot.LoggedInUser.Should().NotBeNull();
				snapshot.LoggedInUser!.Value.LoginName.Should().Be("tester");
				snapshot.TokenIsValid.Should().BeTrue();
				snapshot.LocalAuthorizationError.Should().BeNull();
				snapshot.ValidationPending.Should().BeFalse();
			}
			finally
			{
				releaseValidate.Set();
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task RefreshTokensSucceedsWhenPostRefreshValidationFailsWithARequestException()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					throw new HttpRequestException("validate endpoint is temporarily unreachable");
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeTrue();
			authService.AccessToken.Should().Be("new-access");

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public async Task RevokeTokensClearsLocalCredentialsWhenTheRevokeRequestFails()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/revoke", StringComparison.Ordinal))
				{
					throw new HttpRequestException("revoke endpoint is unreachable");
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var revoked = await authService.RevokeTokens();

			revoked.Should().BeFalse();
			authService.HasTokens.Should().BeFalse();
			authService.AccessToken.Should().BeNull();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().BeNull();
			storedCredentials.RefreshToken.Should().BeNull();
		}

		[Fact]
		public async Task GetLoginUrlReturnsNullWhenTheDeviceFlowCannotBeStarted()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.BadRequest);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var loginUrl = await authService.GetLoginUrl("https://localhost/callback");

			loginUrl.Should().BeNull();
			authService.PendingDeviceAuthorization.Should().BeNull();
			authService.LocalAuthorizationError.Should().NotBeNullOrWhiteSpace();

			// Starting a new login clears the previous failure.
			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			authorizationUrl.Should().StartWith("https://id.twitch.tv/oauth2/authorize");
			authService.LocalAuthorizationError.Should().BeNull();
		}

		[Fact]
		public async Task RefreshTokensRetriesPersistingPendingCredentialsBeforeReturningSuccess()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.LocalDeviceCode);

			var tokenRequestCount = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenRequestCount++;
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			try
			{
				// Block persistence by replacing the data folder with a file.
				Directory.Delete(_dataPath, recursive: true);
				File.WriteAllText(_dataPath, "blocked");

				var firstRefresh = await authService.RefreshTokens(force: true);
				firstRefresh.Should().BeFalse();
				authService.AccessToken.Should().Be("new-access");
				tokenRequestCount.Should().Be(1);

				var blockedRetry = await authService.RefreshTokens();
				blockedRetry.Should().BeFalse();
				tokenRequestCount.Should().Be(1, "retrying pending persistence must not rotate the tokens again");

				File.Delete(_dataPath);
				Directory.CreateDirectory(_dataPath);

				var retried = await authService.RefreshTokens();
				retried.Should().BeTrue();
				tokenRequestCount.Should().Be(1);

				var storedCredentials = LoadStoredCredentials();
				storedCredentials.AccessToken.Should().Be("new-access");
				storedCredentials.RefreshToken.Should().Be("new-refresh");
			}
			finally
			{
				if (File.Exists(_dataPath))
				{
					File.Delete(_dataPath);
				}
			}
		}

		[Fact]
		public async Task AuthBackendUriMustUseHttpsUnlessItIsLoopback()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new InvalidOperationException("A non-loopback HTTP auth back-end must not be used");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, $"http://{AUTH_BACKEND_HOST}/auth/");

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");

				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);
				handler.Requests.Should().NotContain(request => IsAuthBackendRequest(request));
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task AuthorizationErrorsAreReportedAndCleared()
		{
			var handler = new StubHttpMessageHandler((request, _) => new HttpResponseMessage(HttpStatusCode.OK));
			var authService = CreateAuthService(handler);

			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var state = ExtractState(authorizationUrl);
			var redirectUri = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state + "0");

			redirectUri.Should().BeNull();
			authService.LocalAuthorizationError.Should().NotBeNullOrWhiteSpace();

			authService.AuthorizationUrl("https://localhost/callback");
			authService.LocalAuthorizationError.Should().BeNull();

			var errorAuthorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var errorState = ExtractState(errorAuthorizationUrl);
			authService.ReportAuthorizationErrorForPendingState(errorState, "Twitch did not authorize the login: access_denied").Should().BeTrue();
			authService.LocalAuthorizationError.Should().Contain("access_denied");

			await authService.RevokeTokens();
			authService.LocalAuthorizationError.Should().BeNull();
		}

		[Fact]
		public async Task LocalRefreshPermanentRejectionWithoutABackendMarksReauthorizationRequired()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse("{\"status\":400,\"message\":\"invalid refresh token\"}", HttpStatusCode.BadRequest);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);
			authService.HasTokens.Should().BeTrue();
			handler.Requests.Should().ContainSingle(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal));

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public async Task LocalRefreshTransientFailureWithoutABackendDoesNotRequireReauthorization()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);
			authService.HasTokens.Should().BeTrue();

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public async Task PermanentValidationFailureAfterBackendRefreshReturnsFalseWithoutALocalRetry()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var backendRefreshCount = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					backendRefreshCount++;
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.Unauthorized);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);
			backendRefreshCount.Should().Be(1);
			handler.Requests.Should().NotContain(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal));

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public async Task PermanentValidationFailureAfterLocalRefreshReturnsFalse()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.Unauthorized);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);
			authService.AccessToken.Should().Be("new-access");
			handler.Requests.Should().NotContain(request => IsAuthBackendRequest(request));

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public async Task TransientPostRefreshValidationStillSucceedsWhenStatusWasUnauthorized()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var backendRefreshCount = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					backendRefreshCount++;
					if (backendRefreshCount == 1)
					{
						return new HttpResponseMessage(HttpStatusCode.Unauthorized);
					}

					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse("{\"status\":503,\"message\":\"service unavailable\"}", HttpStatusCode.ServiceUnavailable);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var firstRefresh = await authService.RefreshTokens(force: true);
			firstRefresh.Should().BeFalse();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);

			var secondRefresh = await authService.RefreshTokens(force: true);

			secondRefresh.Should().BeTrue();
			authService.AccessToken.Should().Be("new-access");
			backendRefreshCount.Should().Be(2);

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public async Task OrdinaryValidation401RefreshesInsteadOfPermanentlyRejectingTheTokenPair()
		{
			SeedCredentials("expired-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var validateCalls = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					validateCalls++;
					return validateCalls == 1
						? new HttpResponseMessage(HttpStatusCode.Unauthorized)
						: JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var loggedInUser = await authService.FetchLoggedInUserInfoWithRefresh();

			loggedInUser.Should().NotBeNull();
			loggedInUser!.Value.LoginName.Should().Be("tester");
			authService.Status.Should().Be(AuthenticationStatus.Authenticated);
			authService.AccessToken.Should().Be("new-access");
			authService.TokenIsValid.Should().BeTrue();
			validateCalls.Should().Be(2);

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public async Task OrdinaryValidation401DoesNotPermanentlyRejectWhenRefreshFailsTransiently()
		{
			SeedCredentials("expired-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.Unauthorized);
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var loggedInUser = await authService.FetchLoggedInUserInfoWithRefresh();

			loggedInUser.Should().BeNull();
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);
			authService.HasTokens.Should().BeTrue();

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public async Task ExpiredPendingDeviceAuthorizationExposesAnErrorOnTheSameStateRead()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson(expiresIn: 1, interval: 10));
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");
				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);

				// Poll briefly instead of sleeping a fixed duration so the check is robust on slow
				// runners. The raw pending entry stays visible until the poller finalizes expiry.
				var timeout = DateTimeOffset.Now.AddSeconds(8);
				var snapshot = await authService.FetchStateSnapshot();
				while ((snapshot.PendingDeviceAuthorization != null || string.IsNullOrWhiteSpace(snapshot.LocalAuthorizationError))
				       && DateTimeOffset.Now < timeout)
				{
					await Task.Delay(50);
					snapshot = await authService.FetchStateSnapshot();
				}

				snapshot.PendingDeviceAuthorization.Should().BeNull();
				snapshot.LocalAuthorizationError.Should().NotBeNullOrWhiteSpace();
				authService.PendingDeviceAuthorization.Should().BeNull();
				authService.LocalAuthorizationError.Should().NotBeNullOrWhiteSpace();
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task PreExpiryInFlightAuthorizedDevicePollStillSucceedsAfterExpiry()
		{
			using var tokenPollStarted = new ManualResetEventSlim(false);
			using var releaseTokenPoll = new ManualResetEventSlim(false);
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					throw new HttpRequestException("The CatCore auth back-end is down");
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson(expiresIn: 3, interval: 1));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenPollStarted.Set();
					releaseTokenPoll.Wait(TimeSpan.FromSeconds(10));
					return JsonResponse(TokenJson("device-access", "device-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			try
			{
				var loginUrl = await authService.GetLoginUrl("https://localhost/callback");
				loginUrl.Should().Be(DEVICE_VERIFICATION_URI);
				var pending = authService.PendingDeviceAuthorization;
				pending.Should().NotBeNull();
				var expiresAt = pending!.Value.ExpiresAt;

				tokenPollStarted.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the poll should start before the device code expires");

				var waitAfterExpiry = expiresAt - DateTimeOffset.Now + TimeSpan.FromMilliseconds(250);
				if (waitAfterExpiry > TimeSpan.Zero)
				{
					await Task.Delay(waitAfterExpiry);
				}

				// The pure getter reports expiry without writing an error while the poll is in flight.
				authService.PendingDeviceAuthorization.Should().BeNull();
				authService.LocalAuthorizationError.Should().BeNull();

				releaseTokenPoll.Set();

				var timeout = DateTimeOffset.Now.AddSeconds(8);
				while (authService.FetchLoggedInUserInfo() == null && DateTimeOffset.Now < timeout)
				{
					await Task.Delay(50);
				}

				authService.AccessToken.Should().Be("device-access");
				authService.FetchLoggedInUserInfo().Should().NotBeNull();
				authService.PendingDeviceAuthorization.Should().BeNull();
				authService.LocalAuthorizationError.Should().BeNull();
			}
			finally
			{
				releaseTokenPoll.Set();
				await authService.RevokeTokens();
			}
		}

		[Fact]
		public async Task AuthorizationErrorCallbackRequiresMatchingPendingState()
		{
			var handler = new StubHttpMessageHandler((request, _) => new HttpResponseMessage(HttpStatusCode.OK));
			var authService = CreateAuthService(handler);

			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var state = ExtractState(authorizationUrl);

			authService.ReportAuthorizationErrorForPendingState(state + "0", "spoofed").Should().BeFalse();
			authService.ReportAuthorizationErrorForPendingState(null, "spoofed").Should().BeFalse();
			authService.LocalAuthorizationError.Should().BeNull();

			authService.ReportAuthorizationErrorForPendingState(state, "Twitch did not authorize the login: access_denied").Should().BeTrue();
			authService.LocalAuthorizationError.Should().Contain("access_denied");

			authService.ReportAuthorizationErrorForPendingState(state, "replayed").Should().BeFalse();
			authService.LocalAuthorizationError.Should().Contain("access_denied").And.NotContain("replayed");
		}

		[Fact]
		public async Task SuccessfulValidationWithNearExpiryTokenRefreshesProactively()
		{
			SeedCredentials("near-expiry-access", "old-refresh", DateTimeOffset.Now.AddMinutes(4.5), TwitchTokenSources.LocalDeviceCode);

			var tokenRequestCount = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenRequestCount++;
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var loggedInUser = await authService.FetchLoggedInUserInfoWithRefresh();

			loggedInUser.Should().NotBeNull();
			loggedInUser!.Value.LoginName.Should().Be("tester");
			tokenRequestCount.Should().Be(1);
			authService.AccessToken.Should().Be("new-access");
			authService.TokenIsValid.Should().BeTrue();

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public async Task NearExpiryValidationKeepsTheValidatedUserWhenTheProactiveRefreshFailsTransiently()
		{
			SeedCredentials("near-expiry-access", "old-refresh", DateTimeOffset.Now.AddMinutes(4.5), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var loggedInUser = await authService.FetchLoggedInUserInfoWithRefresh();

			loggedInUser.Should().NotBeNull();
			authService.AccessToken.Should().Be("near-expiry-access");
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);
			authService.TokenIsValid.Should().BeFalse();
			authService.TokenIsUsable.Should().BeTrue();

			var snapshot = await authService.FetchStateSnapshot();
			snapshot.TokenIsValid.Should().BeFalse();
			snapshot.TokenIsUsable.Should().BeTrue();
			snapshot.LoggedInUser.Should().NotBeNull();
		}

		[Fact]
		public async Task ValidateAccessTokenWithEmptyCredentialsReturnsNull()
		{
			var handler = new StubHttpMessageHandler((request, _) => new HttpResponseMessage(HttpStatusCode.OK));
			var authService = CreateAuthService(handler, null);

			var validationResult = await authService.ValidateAccessToken(TwitchCredentials.Empty());

			validationResult.Should().BeNull();
			handler.Requests.Should().BeEmpty();
		}

		[Fact]
		public async Task PendingCredentialPersistenceIsNotReportedAsLoggedInUntilRetrySucceeds()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			try
			{
				var initialUser = await authService.FetchLoggedInUserInfoWithRefresh();
				initialUser.Should().NotBeNull();
				authService.FetchLoggedInUserInfo().Should().NotBeNull();

				// Block persistence and rotate the tokens so the new pair only exists in memory
				// while the cached logged-in user is still present.
				Directory.Delete(_dataPath, recursive: true);
				File.WriteAllText(_dataPath, "blocked");

				var blockedRefresh = await authService.RefreshTokens(force: true);
				blockedRefresh.Should().BeFalse();
				authService.AccessToken.Should().Be("new-access");

				// Services must not observe a logged-in session while persistence is pending.
				authService.FetchLoggedInUserInfo().Should().BeNull();
				var blockedLookup = await authService.FetchLoggedInUserInfoWithRefresh();
				blockedLookup.Should().BeNull();
				authService.FetchLoggedInUserInfo().Should().BeNull();

				// Once persistence succeeds on retry, the pending credentials are stored and the
				// validated user becomes visible again.
				File.Delete(_dataPath);
				Directory.CreateDirectory(_dataPath);

				var recoveredUser = await authService.FetchLoggedInUserInfoWithRefresh();
				recoveredUser.Should().NotBeNull();
				recoveredUser!.Value.LoginName.Should().Be("tester");
				authService.FetchLoggedInUserInfo().Should().NotBeNull();

				var storedCredentials = LoadStoredCredentials();
				storedCredentials.AccessToken.Should().Be("new-access");
				storedCredentials.RefreshToken.Should().Be("new-refresh");
			}
			finally
			{
				if (File.Exists(_dataPath))
				{
					File.Delete(_dataPath);
				}
			}
		}

		[Fact]
		public async Task LoginCompletionWithPersistenceFailureDoesNotReportLoggedInUntilRetrySucceeds()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse(TokenJson("backend-access", "backend-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			try
			{
				var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
				var state = ExtractState(authorizationUrl);

				Directory.Delete(_dataPath, recursive: true);
				File.WriteAllText(_dataPath, "blocked");

				var redirectUri = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state);
				redirectUri.Should().BeNull();

				authService.AccessToken.Should().Be("backend-access");
				authService.FetchLoggedInUserInfo().Should().BeNull();
				authService.Status.Should().NotBe(AuthenticationStatus.Authenticated);

				File.Delete(_dataPath);
				Directory.CreateDirectory(_dataPath);

				// RefreshTokens retries pending persistence first and promotes the retained validated
				// user back to Authenticated once the credentials are on disk.
				var retried = await authService.RefreshTokens();
				retried.Should().BeTrue();
				authService.Status.Should().Be(AuthenticationStatus.Authenticated);
				authService.FetchLoggedInUserInfo().Should().NotBeNull();
				authService.FetchLoggedInUserInfo()!.Value.LoginName.Should().Be("tester");

				var storedCredentials = LoadStoredCredentials();
				storedCredentials.AccessToken.Should().Be("backend-access");
				storedCredentials.RefreshToken.Should().Be("backend-refresh");
			}
			finally
			{
				if (File.Exists(_dataPath))
				{
					File.Delete(_dataPath);
				}
			}
		}

		[Fact]
		public async Task LoginValidationTransientFailureRecoversViaShortRetry()
		{
			var validateCalls = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					return JsonResponse(TokenJson("login-access", "login-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					validateCalls++;
					return validateCalls == 1
						? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
						: JsonResponse(ValidationJson());
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var state = ExtractState(authorizationUrl);

			var redirectUri = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state);
			redirectUri.Should().BeNull();

			authService.AccessToken.Should().Be("login-access");
			authService.FetchLoggedInUserInfo().Should().BeNull();
			authService.Status.Should().NotBe(AuthenticationStatus.Authenticated);

			var timeout = DateTimeOffset.Now.AddSeconds(10);
			while ((authService.FetchLoggedInUserInfo() == null || authService.Status != AuthenticationStatus.Authenticated)
			       && DateTimeOffset.Now < timeout)
			{
				await Task.Delay(100);
			}

			authService.FetchLoggedInUserInfo().Should().NotBeNull();
			authService.Status.Should().Be(AuthenticationStatus.Authenticated);
			validateCalls.Should().BeGreaterOrEqualTo(2);
		}

		[Fact]
		public async Task LoginCompletionResetsStaleUnauthorizedStatusBeforeValidation()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					if (request.RequestUri!.AbsolutePath.EndsWith("/refresh", StringComparison.Ordinal))
					{
						return new HttpResponseMessage(HttpStatusCode.Unauthorized);
					}

					return JsonResponse(TokenJson("login-access", "login-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var firstRefresh = await authService.RefreshTokens(force: true);
			firstRefresh.Should().BeFalse();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);

			var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
			var state = ExtractState(authorizationUrl);

			await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state);

			authService.AccessToken.Should().Be("login-access");
			authService.Status.Should().Be(AuthenticationStatus.Initializing);
			authService.FetchLoggedInUserInfo().Should().BeNull();
		}

		[Fact]
		public async Task BackendRefreshTransportRetryThenPermanentStatusDoesNotMarkReauthorizationRequired()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.AuthBackend);

			var backendRefreshAttempts = 0;
			var localTokenAttempts = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (IsAuthBackendRequest(request))
				{
					backendRefreshAttempts++;
					if (backendRefreshAttempts == 1)
					{
						throw new HttpRequestException("connection reset after the refresh request was sent");
					}

					return JsonResponse("{\"status\":400,\"message\":\"invalid_grant\"}", HttpStatusCode.BadRequest);
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					localTokenAttempts++;
					return JsonResponse("{\"status\":400,\"message\":\"invalid client\"}", HttpStatusCode.BadRequest);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			var refreshed = await authService.RefreshTokens(force: true);

			refreshed.Should().BeFalse();
			backendRefreshAttempts.Should().Be(2);
			localTokenAttempts.Should().Be(1);
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);
			authService.HasTokens.Should().BeTrue();

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.RefreshToken.Should().Be("old-refresh");
		}

		[Fact]
		public void FetchCachedStateSnapshotDoesNotPerformNetworkWork()
		{
			SeedCredentials("cached-access", "cached-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
				throw new InvalidOperationException("A cached state snapshot must not perform network requests"));
			var authService = CreateAuthService(handler, null);

			var snapshot = authService.FetchCachedStateSnapshot();

			// Tokens are loaded but no user has been validated yet; the cached snapshot reports
			// pending without contacting the network.
			snapshot.ValidationPending.Should().BeTrue();
			snapshot.TokenIsValid.Should().BeTrue();
			snapshot.TokenIsUsable.Should().BeTrue();
			snapshot.LoggedInUser.Should().BeNull();
			snapshot.PendingDeviceAuthorization.Should().BeNull();
			handler.Requests.Should().BeEmpty();
		}

		[Fact]
		public async Task FetchCachedStateSnapshotReportsNotPendingOnceUserIsResolved()
		{
			SeedCredentials("cached-access", "cached-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);

			var handler = new StubHttpMessageHandler((request, _) =>
				request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal)
					? JsonResponse(ValidationJson())
					: new HttpResponseMessage(HttpStatusCode.OK));
			var authService = CreateAuthService(handler, null);

			var resolvedUser = await authService.FetchLoggedInUserInfoWithRefresh();
			resolvedUser.Should().NotBeNull();
			var requestsAfterValidation = handler.Requests.Count;

			var snapshot = authService.FetchCachedStateSnapshot();

			snapshot.ValidationPending.Should().BeFalse();
			snapshot.LoggedInUser.Should().NotBeNull();
			handler.Requests.Count.Should().Be(requestsAfterValidation);
		}

		[Fact]
		public async Task TransientValidationWithUsableTokenDoesNotRotateTokens()
		{
			SeedCredentials("valid-access", "valid-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);

			var validateCalls = 0;
			var tokenCalls = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					validateCalls++;
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenCalls++;
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var loggedInUser = await authService.FetchLoggedInUserInfoWithRefresh();

			loggedInUser.Should().BeNull();
			validateCalls.Should().Be(1);
			tokenCalls.Should().Be(0);
			authService.AccessToken.Should().Be("valid-access");
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);
			authService.FetchLoggedInUserInfo().Should().BeNull();

			var snapshot = await authService.FetchStateSnapshot();
			snapshot.LoggedInUser.Should().BeNull();
			snapshot.ValidationPending.Should().BeTrue();
			tokenCalls.Should().Be(0);
		}

		[Fact]
		public async Task FetchStateSnapshotValidationPendingIsFalseWithoutTokensOrWithAuthorizationError()
		{
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					throw new InvalidOperationException("A usable token must not be rotated after a transient validation failure");
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});

			var noTokenService = CreateAuthService(handler, null);
			var noTokenSnapshot = await noTokenService.FetchStateSnapshot();
			noTokenSnapshot.LoggedInUser.Should().BeNull();
			noTokenSnapshot.ValidationPending.Should().BeFalse();
			noTokenService.FetchCachedStateSnapshot().ValidationPending.Should().BeFalse();

			SeedCredentials("valid-access", "valid-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);
			var errorService = CreateAuthService(handler, null);
			var authorizationUrl = errorService.AuthorizationUrl("https://localhost/callback");
			var errorState = ExtractState(authorizationUrl);
			errorService.ReportAuthorizationErrorForPendingState(errorState, "Twitch did not authorize the login: access_denied").Should().BeTrue();

			var errorSnapshot = await errorService.FetchStateSnapshot();
			errorSnapshot.LoggedInUser.Should().BeNull();
			errorSnapshot.LocalAuthorizationError.Should().NotBeNullOrWhiteSpace();
			errorSnapshot.ValidationPending.Should().BeFalse();
			errorService.FetchCachedStateSnapshot().ValidationPending.Should().BeFalse();
		}

		[Fact]
		public async Task SuccessfulRefreshWithUnresolvedUserDoesNotRotateAgain()
		{
			SeedCredentials("old-access", "old-refresh", DateTimeOffset.Now.AddMinutes(-10), TwitchTokenSources.LocalDeviceCode);

			var validateCalls = 0;
			var tokenCalls = 0;
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					validateCalls++;
					return validateCalls == 1
						? new HttpResponseMessage(HttpStatusCode.Unauthorized)
						: new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenCalls++;
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var loggedInUser = await authService.FetchLoggedInUserInfoWithRefresh();

			loggedInUser.Should().BeNull();
			validateCalls.Should().Be(2);
			tokenCalls.Should().Be(1);
			authService.AccessToken.Should().Be("new-access");
			authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);

			var storedCredentials = LoadStoredCredentials();
			storedCredentials.AccessToken.Should().Be("new-access");
			storedCredentials.RefreshToken.Should().Be("new-refresh");
		}

		[Fact]
		public void ChannelDataAvailabilityRequiresEveryExpectedChannel()
		{
			KittenApiService.AreAllExpectedChannelsAvailable(new[] {"111", "222"}, new[] {"111", "222"}).Should().BeTrue();
			KittenApiService.AreAllExpectedChannelsAvailable(new[] {"111"}, new[] {"111", "222"}).Should().BeTrue();
			KittenApiService.AreAllExpectedChannelsAvailable(new[] {"111", "222"}, new[] {"111"}).Should().BeFalse("a missing additional channel must make the data incomplete");
			KittenApiService.AreAllExpectedChannelsAvailable(Array.Empty<string>(), new[] {"111"}).Should().BeFalse();
			KittenApiService.AreAllExpectedChannelsAvailable(new[] {"111"}, null).Should().BeFalse();
			KittenApiService.AreAllExpectedChannelsAvailable(null, new[] {"111"}).Should().BeFalse();
		}

		[Fact]
		public async Task CachedStateSnapshotHidesUserAndPendingForScopeMismatch()
		{
			SeedCredentials("valid-access", "valid-refresh", DateTimeOffset.Now.AddHours(1), TwitchTokenSources.LocalDeviceCode);

			var validateCalls = 0;
			var missingScopes = RequiredScopes.Where(scope => !string.Equals(scope, "chat:read", StringComparison.Ordinal)).ToArray();
			var handler = new StubHttpMessageHandler((request, _) =>
			{
				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson(expiresIn: 900, interval: 60));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					validateCalls++;
					return validateCalls == 1
						? JsonResponse(ValidationJson())
						: JsonResponse(ValidationJson(missingScopes));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					return JsonResponse(TokenJson("new-access", "new-refresh"));
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler, null);

			var resolvedUser = await authService.FetchLoggedInUserInfoWithRefresh();
			resolvedUser.Should().NotBeNull();

			var refreshed = await authService.RefreshTokens(force: true);
			refreshed.Should().BeFalse();
			authService.Status.Should().Be(AuthenticationStatus.Unauthorized);

			var cachedSnapshot = authService.FetchCachedStateSnapshot();
			cachedSnapshot.LoggedInUser.Should().BeNull();
			cachedSnapshot.ValidationPending.Should().BeFalse();

			var snapshot = await authService.FetchStateSnapshot();
			snapshot.LoggedInUser.Should().BeNull();
			snapshot.ValidationPending.Should().BeFalse();

			// Also verify the bounded-lock timeout fallback uses the same rejection filtering.
			var updateLocker = (SemaphoreSlim)typeof(TwitchAuthService)
				.GetField("_loggedInUserUpdateLocker", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
				.GetValue(authService)!;
			updateLocker.Wait();
			try
			{
				var timeoutSnapshot = await authService.FetchStateSnapshot();
				timeoutSnapshot.LoggedInUser.Should().BeNull();
				timeoutSnapshot.ValidationPending.Should().BeFalse();
			}
			finally
			{
				updateLocker.Release();
			}

			// The pending-device branch of the full snapshot must apply the same muted visibility.
			var deviceLoginUrl = await authService.GetLoginUrl("https://localhost/callback");
			deviceLoginUrl.Should().Be(DEVICE_VERIFICATION_URI);
			authService.PendingDeviceAuthorization.Should().NotBeNull();

			var pendingSnapshot = await authService.FetchStateSnapshot();
			pendingSnapshot.PendingDeviceAuthorization.Should().NotBeNull();
			pendingSnapshot.LoggedInUser.Should().BeNull();
			pendingSnapshot.ValidationPending.Should().BeFalse();
		}

		[Fact]
		public async Task ScheduledRecoveryRetrySkipsWhileDeviceAuthorizationIsPending()
		{
			var validateCalls = 0;
			var tokenCalls = 0;
			var handler = new StubHttpMessageHandler((request, body) =>
			{
				if (IsAuthBackendRequest(request))
				{
					if (string.IsNullOrEmpty(body))
					{
						throw new HttpRequestException("The CatCore auth back-end probe is down");
					}

					return JsonResponse(TokenJson("login-access", "login-refresh"));
				}

				if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
				{
					return JsonResponse(DeviceAuthorizationJson(expiresIn: 900, interval: 60));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
				{
					tokenCalls++;
					return JsonResponse(TokenJson("device-access", "device-refresh"));
				}

				if (request.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
				{
					validateCalls++;
					return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
				}

				return new HttpResponseMessage(HttpStatusCode.OK);
			});
			var authService = CreateAuthService(handler);

			try
			{
				var deviceLoginUrl = await authService.GetLoginUrl("https://localhost/callback");
				deviceLoginUrl.Should().Be(DEVICE_VERIFICATION_URI);
				authService.PendingDeviceAuthorization.Should().NotBeNull();

				var authorizationUrl = authService.AuthorizationUrl("https://localhost/callback");
				var state = ExtractState(authorizationUrl);
				var redirectUri = await authService.GetTokensByAuthorizationCode("code-1", "https://localhost/callback", state);
				redirectUri.Should().BeNull();
				validateCalls.Should().Be(1);
				tokenCalls.Should().Be(0);
				authService.Status.Should().NotBe(AuthenticationStatus.Unauthorized);

				// The login validation failure scheduled a 5 second recovery retry; while the
				// device authorization is pending that retry must skip validation/refresh.
				await Task.Delay(TimeSpan.FromSeconds(6));

				validateCalls.Should().Be(1, "scheduled recovery must not validate while a device authorization is pending");
				tokenCalls.Should().Be(0);
				authService.PendingDeviceAuthorization.Should().NotBeNull();

				var forcedRefreshSource = (CancellationTokenSource?)typeof(TwitchAuthService)
					.GetField("_forcedRefreshCancellationTokenSource", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
					.GetValue(authService);
				forcedRefreshSource.Should().NotBeNull("the skipped recovery must keep a lightweight recheck scheduled");
				forcedRefreshSource!.IsCancellationRequested.Should().BeFalse();
			}
			finally
			{
				await authService.RevokeTokens();
			}
		}

		private static string ExtractState(string authorizationUrl)
		{
			var match = Regex.Match(authorizationUrl, "[?&]state=([0-9a-f]+)");
			match.Success.Should().BeTrue();
			return match.Groups[1].Value;
		}

		private TwitchAuthService CreateAuthService(StubHttpMessageHandler handler, string? authServerUri = "https://catcore.test/auth/")
		{
			Directory.CreateDirectory(_dataPath);
			var authService = new TwitchAuthService(
				new LoggerConfiguration().CreateLogger(),
				new TestKittenPathProvider(_dataPath),
				new TestConstants(authServerUri),
				new Version(2, 0, 0),
				handler,
				new PlaintextCredentialsProtector());
			_createdAuthServices.Add(authService);
			return authService;
		}

		private void SeedCredentials(string accessToken, string refreshToken, DateTimeOffset validUntil, string? tokenSource)
		{
			Directory.CreateDirectory(_dataPath);
			var credentials = new TwitchCredentials(accessToken, refreshToken, validUntil, tokenSource);
			File.WriteAllText(GetCredentialsFilePath(), JsonSerializer.Serialize(credentials, new JsonSerializerOptions { WriteIndented = true }));
		}

		private TwitchCredentials LoadStoredCredentials()
		{
			var json = File.ReadAllText(GetCredentialsFilePath());
			return JsonSerializer.Deserialize<TwitchCredentials>(json)!;
		}

		private string GetCredentialsFilePath() => Path.Combine(_dataPath, "CatCoreCredentials - Twitch.json");

		private static bool IsAuthBackendRequest(HttpRequestMessage request)
		{
			return string.Equals(request.RequestUri?.Host, AUTH_BACKEND_HOST, StringComparison.Ordinal);
		}

		private static string DeviceAuthorizationJson(string verificationUri = DEVICE_VERIFICATION_URI, int expiresIn = 900, int interval = 1)
		{
			return JsonSerializer.Serialize(new
			{
				device_code = "device-code-1",
				user_code = "ABCD1234",
				verification_uri = verificationUri,
				expires_in = expiresIn,
				interval
			});
		}

		private static string TokenJson(string accessToken, string refreshToken)
		{
			return JsonSerializer.Serialize(new
			{
				access_token = accessToken,
				refresh_token = refreshToken,
				token_type = "bearer",
				scope = RequiredScopes,
				expires_in = 14400
			});
		}

		private static string ValidationJson(string[]? scopes = null)
		{
			return JsonSerializer.Serialize(new
			{
				client_id = "test-client-id",
				login = "tester",
				user_id = "12345",
				scopes = scopes ?? RequiredScopes,
				expires_in = 14400
			});
		}

		private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
		{
			return new HttpResponseMessage(statusCode)
			{
				Content = new StringContent(json, Encoding.UTF8, "application/json")
			};
		}

		public void Dispose()
		{
			foreach (var authService in _createdAuthServices)
			{
				try
				{
					authService.CancelScheduledOperationsForTests();
				}
				catch (ObjectDisposedException)
				{
					// Best effort test cleanup only.
				}
			}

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

		private sealed class StubHttpMessageHandler : HttpMessageHandler
		{
			private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _handler;

			public List<HttpRequestMessage> Requests { get; } = new();
			public List<string> RequestBodies { get; } = new();

			public StubHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> handler)
			{
				_handler = handler;
			}

			protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var requestBody = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
				Requests.Add(request);
				RequestBodies.Add(requestBody);

				return _handler(request, requestBody);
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

		private sealed class TestConstants : ConstantsBase
		{
			private readonly string? _authServerUri;

			public TestConstants(string? authServerUri)
			{
				_authServerUri = authServerUri;
			}

			internal override string TwitchClientId => "test-client-id";

			internal override string CatCoreAuthServerUri => _authServerUri!;
		}
	}
}
