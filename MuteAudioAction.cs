using Sufficit.Asterisk.Manager.Action;

namespace AsteriskZoho
{
    /// <summary>
    /// AMI MuteAudio action (not provided by Sufficit; custom ManagerAction).
    /// </summary>
    public sealed class MuteAudioAction : ManagerAction
    {
        public override string Action => "MuteAudio";

        public string Channel { get; set; } = "";
        public string Direction { get; set; } = "both";
        public string State { get; set; } = "on";
    }
}
