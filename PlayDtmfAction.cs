using Sufficit.Asterisk.Manager.Action;

namespace AsteriskZoho
{
    /// <summary>
    /// AMI PlayDTMF action (not provided by Sufficit; custom ManagerAction).
    /// Sends a single DTMF digit on a channel.
    /// </summary>
    public sealed class PlayDtmfAction : ManagerAction
    {
        public override string Action => "PlayDTMF";

        public string Channel { get; set; } = "";
        public string Digit { get; set; } = "";

        /// <summary>Tone length in milliseconds. Asterisk's default is 100, which some IVRs miss.</summary>
        public int Duration { get; set; } = 250;

        /// <summary>
        /// When true, emulate a received digit on this channel (as if the endpoint pressed
        /// the key) so Asterisk features, WaitExten, and bridged peers see it. Without this,
        /// PlayDTMF only plays tones toward the endpoint.
        /// </summary>
        public bool Receive { get; set; } = true;
    }
}
