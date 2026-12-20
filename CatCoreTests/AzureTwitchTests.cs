using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using CatCore.Azure.Http;
using CatCore.Azure.Services.Twitch;
using FluentAssertions;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Xunit;

namespace CatCoreTests
{
	/// <summary>
	/// Serializes tests that temporarily mutate process-wide environment variables so other test
	/// collections cannot observe the scoped values concurrently.
	/// </summary>
	[CollectionDefinition("AzureEnvironment", DisableParallelization = true)]
	public class AzureEnvironmentCollection
	{
	}

	[Collection("AzureEnvironment")]
	public class AzureTwitchTests
	{
		[Fact]
		public void TokenResponseSuccessMapsToOk()
		{
			using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
			TwitchTokenResponse.Success(stream).ToHttpStatusCode().Should().Be(HttpStatusCode.OK);
		}

		[Theory]
		[InlineData(429, null, 429)]
		[InlineData(408, null, 504)]
		[InlineData(504, null, 504)]
		[InlineData(500, null, 502)]
		[InlineData(502, null, 502)]
		[InlineData(404, null, 502)]
		[InlineData(409, null, 502)]
		[InlineData(422, null, 502)]
		[InlineData(418, null, 502)] // Any other 4xx status is retryable rather than a permanent token rejection.
		[InlineData(400, "invalid client", 502)]
		[InlineData(400, "invalid client secret", 502)]
		[InlineData(403, "invalid client", 502)]
		[InlineData(400, "invalid client and invalid grant", 502)] // invalid client wins over invalid grant.
		[InlineData(400, "invalid grant", 400)]
		[InlineData(400, "invalid request", 401)]
		[InlineData(401, null, 401)]
		[InlineData(403, null, 401)]
		[InlineData(400, null, 401)]
		public void TokenResponseFailureMapsTwitchStatus(int twitchStatus, string? errorMessage, int expectedHttpStatus)
		{
			var response = TwitchTokenResponse.Failure((HttpStatusCode)twitchStatus, errorMessage);

			response.ToHttpStatusCode().Should().Be((HttpStatusCode)expectedHttpStatus);
		}

		[Theory]
		[InlineData("{\"message\":\"invalid client secret\",\"error\":\"invalid_client\"}", "invalid client secret")]
		[InlineData("{\"error\":\"invalid_grant\"}", "invalid_grant")]
		[InlineData("{\"message\":123,\"error\":\"fallback_error\"}", "fallback_error")]
		[InlineData("{\"message\":123}", "{\"message\":123}")]
		[InlineData("[]", "[]")]
		[InlineData("\"text\"", "\"text\"")]
		[InlineData("123", "123")]
		public void ExtractErrorMessageHandlesJsonShapes(string body, string expected)
		{
			TwitchAuthService.ExtractErrorMessage(body).Should().Be(expected);
		}

		[Theory]
		[InlineData(null)]
		[InlineData("")]
		[InlineData("   ")]
		public void ExtractErrorMessageReturnsNullForEmptyBodies(string? body)
		{
			TwitchAuthService.ExtractErrorMessage(body!).Should().BeNull();
		}

		[Fact]
		public void ExtractErrorMessageCapsNonJsonExcerpts()
		{
			var shortHtml = "<html>oops</html>";
			TwitchAuthService.ExtractErrorMessage(shortHtml).Should().Be(shortHtml);

			var exactlyAtLimit = new string('y', 200);
			TwitchAuthService.ExtractErrorMessage(exactlyAtLimit).Should().Be(exactlyAtLimit);

			var oversizedBody = new string('x', 201);
			TwitchAuthService.ExtractErrorMessage(oversizedBody).Should().BeNull();
		}

		[Fact]
		public async Task ReadFormCollectionWithStatusParsesValidBody()
		{
			var request = new FakeHttpRequestData("code=abc&redirect_uri=https%3A%2F%2Fexample.com%2Fcb");

			var result = await request.ReadFormCollectionWithStatusAsync();

			result.Status.Should().Be(FormBodyReadStatus.Success);
			result.Values["code"].Should().Be("abc");
			result.Values["redirect_uri"].Should().Be("https://example.com/cb");

			var values = await new FakeHttpRequestData("refresh_token=token-1").ReadFormCollectionAsync();
			values["refresh_token"].Should().Be("token-1");
		}

		[Theory]
		[InlineData("")]
		[InlineData("   ")]
		[InlineData("\r\n\t")]
		public async Task ReadFormCollectionWithStatusReturnsEmptyForEmptyOrWhitespaceBody(string body)
		{
			var result = await new FakeHttpRequestData(body).ReadFormCollectionWithStatusAsync();

			result.Status.Should().Be(FormBodyReadStatus.Empty);
			result.Values.Count.Should().Be(0);
		}

		[Fact]
		public async Task ReadFormCollectionWithStatusReturnsEmptyForNullBody()
		{
			var result = await new FakeHttpRequestData((Stream?)null).ReadFormCollectionWithStatusAsync();

			result.Status.Should().Be(FormBodyReadStatus.Empty);
			result.Values.Count.Should().Be(0);
		}

		[Fact]
		public async Task ReadFormCollectionWithStatusReturnsTooLargeForOversizedBody()
		{
			var body = new string('a', 4097);

			var result = await new FakeHttpRequestData(body).ReadFormCollectionWithStatusAsync();

			result.Status.Should().Be(FormBodyReadStatus.TooLarge);
			result.Values.Count.Should().Be(0);

			var values = await new FakeHttpRequestData(body).ReadFormCollectionAsync();
			values.Count.Should().Be(0);
		}

		[Fact]
		public async Task GetTokensByAuthorizationCodeSendsExpectedFormBodyAndReturnsTokenJson()
		{
			using var environment = new AzureEnvironmentScope("test-client-id", "test-client-secret");
			const string tokenJson = "{\"access_token\":\"access-1\",\"refresh_token\":\"refresh-1\",\"expires_in\":3600}";
			var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(tokenJson, Encoding.UTF8, "application/json"),
			});
			var service = new TwitchAuthService(new StubHttpClientFactory(handler));

			var response = await service.GetTokensByAuthorizationCode("auth-code-1", "https://localhost/callback");

			response.ToHttpStatusCode().Should().Be(HttpStatusCode.OK);
			(await ReadResponseBodyAsync(response)).Should().Be(tokenJson);

			handler.LastRequest.Should().NotBeNull();
			var request = handler.LastRequest!;
			request.Method.Should().Be(HttpMethod.Post);
			request.Uri.AbsoluteUri.Should().Be("https://id.twitch.tv/oauth2/token");
			request.Uri.Query.Should().BeEmpty();
			request.Uri.OriginalString.Should().NotContain("client_secret").And.NotContain("auth-code-1");

			request.Body.Should().NotBeNull();
			var requestBody = request.Body!;
			requestBody.Should()
				.Contain("client_secret=test-client-secret")
				.And.Contain("code=auth-code-1")
				.And.Contain("redirect_uri=")
				.And.Contain("grant_type=authorization_code");

			var form = HttpUtility.ParseQueryString(requestBody!);
			form["client_id"].Should().Be("test-client-id");
			form["client_secret"].Should().Be("test-client-secret");
			form["code"].Should().Be("auth-code-1");
			form["redirect_uri"].Should().Be("https://localhost/callback");
			form["grant_type"].Should().Be("authorization_code");
		}

		[Fact]
		public async Task RefreshTokensSendsRefreshTokenAndSecretInFormBodyNotUrl()
		{
			using var environment = new AzureEnvironmentScope("test-client-id", "test-client-secret");
			const string tokenJson = "{\"access_token\":\"refreshed-access-1\"}";
			var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(tokenJson, Encoding.UTF8, "application/json"),
			});
			var service = new TwitchAuthService(new StubHttpClientFactory(handler));

			var response = await service.RefreshTokens("refresh-token-1");

			response.ToHttpStatusCode().Should().Be(HttpStatusCode.OK);
			(await ReadResponseBodyAsync(response)).Should().Be(tokenJson);

			handler.LastRequest.Should().NotBeNull();
			var request = handler.LastRequest!;
			request.Method.Should().Be(HttpMethod.Post);
			request.Uri.AbsoluteUri.Should().Be("https://id.twitch.tv/oauth2/token");
			request.Uri.Query.Should().BeEmpty();
			request.Uri.OriginalString.Should().NotContain("refresh-token-1").And.NotContain("client_secret").And.NotContain("test-client-secret");

			request.Body.Should().NotBeNull();
			var requestBody = request.Body!;
			requestBody.Should()
				.Contain("refresh_token=refresh-token-1")
				.And.Contain("client_secret=test-client-secret")
				.And.Contain("grant_type=refresh_token");

			var form = HttpUtility.ParseQueryString(requestBody!);
			form["client_id"].Should().Be("test-client-id");
			form["client_secret"].Should().Be("test-client-secret");
			form["refresh_token"].Should().Be("refresh-token-1");
			form["grant_type"].Should().Be("refresh_token");
		}

		[Fact]
		public async Task TokenRequestHttpRequestExceptionMapsToRetryableBadGateway()
		{
			using var environment = new AzureEnvironmentScope("test-client-id", "test-client-secret");
			var handler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("simulated DNS failure for test-client-secret"));
			var service = new TwitchAuthService(new StubHttpClientFactory(handler));

			var response = await service.RefreshTokens("refresh-token-1");

			response.ToHttpStatusCode().Should().Be(HttpStatusCode.BadGateway);
			response.ErrorMessage.Should().Be("Twitch token request failed");
			response.ErrorMessage.Should().NotContain("test-client-secret").And.NotContain("refresh-token-1");
			response.Body.Should().BeNull();
		}

		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public async Task TokenRequestCancellationMapsToRetryableGatewayTimeout(bool useTaskCanceledException)
		{
			using var environment = new AzureEnvironmentScope("test-client-id", "test-client-secret");
			var handler = new StubHttpMessageHandler((_, _) => ThrowCanceledException(useTaskCanceledException));
			var service = new TwitchAuthService(new StubHttpClientFactory(handler));

			var response = await service.RefreshTokens("refresh-token-1");

			response.ToHttpStatusCode().Should().Be(HttpStatusCode.GatewayTimeout);
			response.ErrorMessage.Should().Be("Twitch token request timed out");
			response.ErrorMessage.Should().NotContain("test-client-secret").And.NotContain("refresh-token-1");
			response.Body.Should().BeNull();
		}

		[Theory]
		[InlineData("{\"message\":\"invalid client secret\"}", 502, "invalid client secret")]
		[InlineData("{\"message\":\"invalid grant\"}", 400, "invalid grant")]
		public async Task NonSuccessTokenResponseMapsStatusAndExtractsErrorMessage(string responseBody, int expectedHttpStatus, string expectedErrorMessage)
		{
			using var environment = new AzureEnvironmentScope("test-client-id", "test-client-secret");
			var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
			{
				Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
			});
			var service = new TwitchAuthService(new StubHttpClientFactory(handler));

			var response = await service.RefreshTokens("refresh-token-1");

			response.ToHttpStatusCode().Should().Be((HttpStatusCode)expectedHttpStatus);
			response.ErrorMessage.Should().Be(expectedErrorMessage);
			response.Body.Should().BeNull();
			handler.LastRequest.Should().NotBeNull();
			handler.LastRequest!.Uri.Query.Should().BeEmpty();
		}

		private static async Task<string> ReadResponseBodyAsync(TwitchTokenResponse response)
		{
			response.Body.Should().NotBeNull();
			using var reader = new StreamReader(response.Body!);
			return await reader.ReadToEndAsync();
		}

		private static HttpResponseMessage ThrowCanceledException(bool useTaskCanceledException)
		{
			if (useTaskCanceledException)
			{
				throw new TaskCanceledException("simulated timeout");
			}

			throw new OperationCanceledException("simulated timeout");
		}

		private sealed class StubHttpClientFactory : IHttpClientFactory
		{
			private readonly HttpMessageHandler _handler;

			public StubHttpClientFactory(HttpMessageHandler handler)
			{
				_handler = handler;
			}

			public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
		}

		private sealed class StubHttpMessageHandler : HttpMessageHandler
		{
			private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

			public StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
			{
				_responder = responder;
			}

			public CapturedRequest? LastRequest { get; private set; }

			protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
				LastRequest = new CapturedRequest(request.Method, request.RequestUri!, body);
				return _responder(request, body);
			}
		}

		private sealed class CapturedRequest
		{
			public CapturedRequest(HttpMethod method, Uri uri, string? body)
			{
				Method = method;
				Uri = uri;
				Body = body;
			}

			public HttpMethod Method { get; }

			public Uri Uri { get; }

			public string? Body { get; }
		}

		private sealed class AzureEnvironmentScope : IDisposable
		{
			private readonly string? _previousClientId = Environment.GetEnvironmentVariable("Twitch_CatCore_ClientId");
			private readonly string? _previousClientSecret = Environment.GetEnvironmentVariable("Twitch_CatCore_ClientSecret");

			public AzureEnvironmentScope(string clientId, string clientSecret)
			{
				Environment.SetEnvironmentVariable("Twitch_CatCore_ClientId", clientId);
				Environment.SetEnvironmentVariable("Twitch_CatCore_ClientSecret", clientSecret);
			}

			public void Dispose()
			{
				Environment.SetEnvironmentVariable("Twitch_CatCore_ClientId", _previousClientId);
				Environment.SetEnvironmentVariable("Twitch_CatCore_ClientSecret", _previousClientSecret);
			}
		}

		private sealed class FakeHttpRequestData : HttpRequestData
		{
			public FakeHttpRequestData(string body)
				: this(new MemoryStream(Encoding.UTF8.GetBytes(body)))
			{
			}

			public FakeHttpRequestData(Stream? body)
				: base(new FakeFunctionContext())
			{
				Body = body!;
			}

			public override Stream Body { get; }

			public override HttpHeadersCollection Headers { get; } = new();

			public override IReadOnlyCollection<IHttpCookie> Cookies { get; } = Array.Empty<IHttpCookie>();

			public override Uri Url { get; } = new("https://localhost/test");

			public override IEnumerable<ClaimsIdentity> Identities { get; } = Array.Empty<ClaimsIdentity>();

			public override string Method { get; } = "POST";

			public override HttpResponseData CreateResponse() => throw new NotSupportedException();
		}

		private sealed class FakeFunctionContext : FunctionContext
		{
			public override string InvocationId => "test-invocation";

			public override string FunctionId => "test-function";

			public override TraceContext TraceContext => throw new NotSupportedException();

			public override BindingContext BindingContext => throw new NotSupportedException();

			public override RetryContext RetryContext => throw new NotSupportedException();

			public override IServiceProvider InstanceServices { get; set; } = null!;

			public override FunctionDefinition FunctionDefinition => throw new NotSupportedException();

			public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();

			public override IInvocationFeatures Features => throw new NotSupportedException();
		}
	}
}
