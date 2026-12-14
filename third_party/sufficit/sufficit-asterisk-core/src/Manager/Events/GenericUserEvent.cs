using Sufficit.Asterisk.Manager.Events.Abstracts;
using System;
using System.Collections.Generic;

namespace Sufficit.Asterisk.Manager.Events
{
    /// <summary>
    /// Concrete UserEvent used when no typed class is registered for a dialplan UserEvent.
    /// Captures common channel fields and a case-insensitive bag of all AMI key/value pairs.
    /// </summary>
    /// <remarks>
    /// AMI packets arrive as Event: UserEvent with UserEvent: &lt;Name&gt; plus custom keys.
    /// <see cref="ManagerEventBuilder"/> constructs this type for unregistered userevent names
    /// so applications can handle free-form dialplan events without per-event registration.
    /// Typed subclasses of <see cref="UserEvent"/> can still be registered for strong typing.
    /// </remarks>
    public class GenericUserEvent : UserEvent
    {
        /// <summary>
        /// Dialplan UserEvent name (e.g. StartExternalIncoming, ExternalCallAnswered).
        /// </summary>
        public string? UserEventName { get; set; }

        public string? Channel { get; set; }

        public string? UniqueId { get; set; }

        public string? LinkedId { get; set; }

        public string? AccountCode { get; set; }

        public string? Caller { get; set; }

        public string? Callee { get; set; }

        public string? CallDuration { get; set; }

        public string? CallStartTimeGMT { get; set; }

        public string? CallDirection { get; set; }

        /// <summary>
        /// Matches dialplan key peersToRing (AMI key peerstoring after lowercasing).
        /// </summary>
        public string? PeersToRing { get; set; }

        public string? MixMonitorId { get; set; }

        /// <summary>
        /// Full AMI attribute bag (case-insensitive keys), including keys that map to properties.
        /// Always non-null after <see cref="PopulateValues"/>.
        /// </summary>
        public IDictionary<string, string> Values { get; private set; }
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Copies the raw AMI packet and any leftover unknown attributes into <see cref="Values"/>.
        /// Called by ManagerEventBuilder after property setters run.
        /// </summary>
        public void PopulateValues(
            IDictionary<string, string>? packetAttributes,
            IDictionary<string, string>? leftoverAttributes)
        {
            var bag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (packetAttributes != null)
            {
                foreach (var kv in packetAttributes)
                {
                    if (kv.Key == null) continue;
                    bag[kv.Key] = kv.Value ?? string.Empty;
                }
            }

            if (leftoverAttributes != null)
            {
                foreach (var kv in leftoverAttributes)
                {
                    if (kv.Key == null) continue;
                    // Prefer leftover only if not already present (packet is source of truth)
                    if (!bag.ContainsKey(kv.Key))
                        bag[kv.Key] = kv.Value ?? string.Empty;
                }
            }

            Values = bag;

            // Ensure UserEventName is set even though "userevent" is skipped by SetAttributes
            if (string.IsNullOrWhiteSpace(UserEventName)
                && bag.TryGetValue("userevent", out var name)
                && !string.IsNullOrWhiteSpace(name))
            {
                UserEventName = name;
            }
        }

        /// <summary>
        /// Convenience lookup into <see cref="Values"/>.
        /// </summary>
        public string? GetValue(string key)
        {
            if (string.IsNullOrEmpty(key) || Values == null) return null;
            return Values.TryGetValue(key, out var v) ? v : null;
        }

        public override string ToString()
        {
            return $"GenericUserEvent Name={UserEventName} Channel={Channel} UniqueId={UniqueId} LinkedId={LinkedId} Caller={Caller} Callee={Callee} Values={Values?.Count ?? 0}";
        }
    }
}
