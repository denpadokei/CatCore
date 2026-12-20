using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using CatCore.Azure.Http;
using CatCore.Azure.Services.Twitch;
using FluentAssertions;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Xunit;

namespace CatCoreTests
{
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
