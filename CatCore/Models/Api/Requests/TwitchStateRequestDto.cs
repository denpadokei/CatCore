using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace CatCore.Models.Api.Requests
{
	internal readonly struct TwitchStateRequestDto
	{
		public bool SelfEnabled { get; }

		/// <remark>
		/// Key being the actual userId and the value being the loginname
		/// </remark>
		public Dictionary<string, string> AdditionalChannelsData { get; }

		public bool ParseBttvEmotes { get; }
		public bool ParseFfzEmotes { get; }
		public bool ParseTwitchEmotes { get; }
		public bool ParseCheermotes { get; }

		/// <summary>
		/// Whether the portal had complete channel data loaded when it sent this request. <c>null</c>
		/// for older portals, which are treated as allowed to update the channel list.
		/// </summary>
		public bool? ChannelDataAvailable { get; }

		[JsonConstructor]
		public TwitchStateRequestDto(bool selfEnabled, Dictionary<string, string> additionalChannelsData, bool parseBttvEmotes, bool parseFfzEmotes, bool parseTwitchEmotes, bool parseCheermotes,
			bool? channelDataAvailable = null)
		{
			SelfEnabled = selfEnabled;
			AdditionalChannelsData = additionalChannelsData;
			ParseBttvEmotes = parseBttvEmotes;
			ParseFfzEmotes = parseFfzEmotes;
			ParseTwitchEmotes = parseTwitchEmotes;
			ParseCheermotes = parseCheermotes;
			ChannelDataAvailable = channelDataAvailable;
		}
	}
}