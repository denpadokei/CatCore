namespace CatCore.Models.Api.Responses
{
	/// <summary>
	/// Result of updating the Twitch settings through the portal. Settings flags are always saved;
	/// channel edits only apply when the Twitch session is ready with complete channel data.
	/// </summary>
	internal readonly struct TwitchStateUpdateResponseDto
	{
		public bool ChannelDataUpdated { get; }

		public TwitchStateUpdateResponseDto(bool channelDataUpdated)
		{
			ChannelDataUpdated = channelDataUpdated;
		}
	}
}
