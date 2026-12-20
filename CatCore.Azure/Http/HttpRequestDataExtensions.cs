using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Azure.Functions.Worker.Http;

namespace CatCore.Azure.Http
{
	/// <summary>
	/// Outcome of reading an application/x-www-form-urlencoded request body.
	/// </summary>
	internal enum FormBodyReadStatus
	{
		/// <summary>
		/// The body was non-empty, within the size limit and parsed into the returned collection.
		/// </summary>
		Success,

		/// <summary>
		/// The request had no body or an empty body.
		/// </summary>
		Empty,

		/// <summary>
		/// The body exceeded the size limit and was ignored; the returned collection is empty.
		/// </summary>
		TooLarge,
	}

	internal readonly struct FormCollectionReadResult
	{
		public NameValueCollection Values { get; }
		public FormBodyReadStatus Status { get; }

		public FormCollectionReadResult(NameValueCollection values, FormBodyReadStatus status)
		{
			Values = values;
			Status = status;
		}
	}

	internal static class HttpRequestDataExtensions
	{
		private const int MaxFormBodyLength = 4096;

		/// <summary>
		/// Reads a small application/x-www-form-urlencoded body. The body is capped so the anonymous
		/// HTTP endpoints cannot be abused to allocate arbitrary amounts of memory.
		/// </summary>
		public static async Task<NameValueCollection> ReadFormCollectionAsync(this HttpRequestData request)
		{
			var result = await request.ReadFormCollectionWithStatusAsync().ConfigureAwait(false);
			return result.Values;
		}

		/// <summary>
		/// Reads a small application/x-www-form-urlencoded body and reports why an empty collection was
		/// returned, so callers can distinguish an oversized body from a missing one in their diagnostics.
		/// </summary>
		public static async Task<FormCollectionReadResult> ReadFormCollectionWithStatusAsync(this HttpRequestData request)
		{
			if (request.Body == null)
			{
				return new FormCollectionReadResult(new NameValueCollection(), FormBodyReadStatus.Empty);
			}

			using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
			var buffer = new char[MaxFormBodyLength + 1];
			var totalRead = 0;
			while (totalRead < buffer.Length)
			{
				var read = await reader.ReadAsync(buffer, totalRead, buffer.Length - totalRead).ConfigureAwait(false);
				if (read == 0)
				{
					break;
				}

				totalRead += read;
			}

			if (totalRead == 0)
			{
				return new FormCollectionReadResult(new NameValueCollection(), FormBodyReadStatus.Empty);
			}

			if (totalRead > MaxFormBodyLength)
			{
				return new FormCollectionReadResult(new NameValueCollection(), FormBodyReadStatus.TooLarge);
			}

			var bodyText = new string(buffer, 0, totalRead);
			if (string.IsNullOrWhiteSpace(bodyText))
			{
				return new FormCollectionReadResult(new NameValueCollection(), FormBodyReadStatus.Empty);
			}

			return new FormCollectionReadResult(HttpUtility.ParseQueryString(bodyText), FormBodyReadStatus.Success);
		}
	}
}
