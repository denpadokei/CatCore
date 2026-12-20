using System;
using System.IO;
using CatCore;
using CatCore.Services.Credentials;
using CatCore.Services.Interfaces;
using CatCore.Services.Twitch;
using FluentAssertions;
using Serilog;
using Xunit;

namespace CatCoreTests
{
	/// <summary>
	/// Tests for the authorization scope handling of the Twitch auth service.
	/// </summary>
	public class TwitchAuthServiceScopeTests : IDisposable
	{
		private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "CatCoreTests-" + Guid.NewGuid().ToString("N"));

		private TwitchAuthService CreateAuthService()
		{
			var logger = new LoggerConfiguration().CreateLogger();
			return new TwitchAuthService(logger, new TestKittenPathProvider(_dataPath), new TestConstants(), new Version(2, 0, 0), new PlaintextCredentialsProtector());
		}

		[Fact]
		public void AuthorizationUrlRequestsTheScopesOfTheOptionalEventSubTypes()
		{
			var authService = CreateAuthService();

			var url = authService.AuthorizationUrl("https://localhost/callback");

			url.Should().Contain("scope=");
			url.Should().Contain("channel:read:hype_train");
			url.Should().Contain("channel:read:goals");
			url.Should().Contain("channel:read:charity");
			url.Should().Contain("channel:read:vips");
			url.Should().Contain("moderation:read");
			url.Should().Contain("moderator:manage:automod");
			url.Should().Contain("moderator:manage:automod_settings");
			url.Should().Contain("moderator:read:blocked_terms");
			url.Should().Contain("moderator:read:moderators");
			url.Should().Contain("moderator:read:shield_mode");
			url.Should().Contain("moderator:read:shoutouts");
			url.Should().Contain("moderator:read:suspicious_users");
			url.Should().Contain("moderator:read:unban_requests");
			url.Should().Contain("moderator:read:vips");
			url.Should().Contain("moderator:read:warnings");
			url.Should().Contain("user:read:whispers");
		}

		[Fact]
		public void AuthorizationUrlStillRequestsTheRequiredScopes()
		{
			var authService = CreateAuthService();

			var url = authService.AuthorizationUrl("https://localhost/callback");

			url.Should().Contain("chat:read");
			url.Should().Contain("chat:edit");
			url.Should().Contain("bits:read");
			url.Should().Contain("channel:read:subscriptions");
			url.Should().Contain("channel:moderate");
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
			internal override string TwitchClientId => "test-client-id";

			internal override string CatCoreAuthServerUri => "https://localhost/auth";
		}
	}
}
