using System;
using System.Collections.Generic;
using System.Text;
using static Sufficit.Asterisk.Common;

namespace Sufficit.Asterisk.Manager
{
    /// <summary>
    ///     Methods for buffer manipulations
    /// </summary>
    public static class IDictionaryExtensions
    {
        /// <summary>
        /// Parses a line in "Key: Value" format and adds it to the strongly-typed dictionary.
        /// Keys are converted to invariant lower case for consistent lookups.
        /// </summary>
        public static void AddKeyValue(this IDictionary<string, string> source, string line)
        {
            // Use a ReadOnlySpan to avoid allocating new strings during parsing.
            // The conversion is done explicitly with .AsSpan() for .NET Standard 2.0 compatibility.
            ReadOnlySpan<char> lineSpan = line.AsSpan();

            int delimiterIndex = lineSpan.IndexOf(':');

            // The validation logic remains the same.
            if (delimiterIndex <= 0)            
                return;            

            // Slice the span instead of creating substrings. No memory allocation here.
            ReadOnlySpan<char> keySpan = lineSpan.Slice(0, delimiterIndex).Trim();
            ReadOnlySpan<char> valueSpan = lineSpan.Slice(delimiterIndex + 1).Trim();

            // The rest of the code works as expected.
            string key = keySpan.ToString().ToLowerInvariant();
            string value = valueSpan.SequenceEqual("<null>".AsSpan()) ? string.Empty : valueSpan.ToString();

            source.Parse(key, value);           
        }

        /// <summary>
        ///     Adds or updates a key-value pair in the specified dictionary.
        /// </summary>
        /// <remarks>
        /// Duplicate identical values are ignored (common when AMI emits both Linkedid and LinkedID
        /// after lowercasing). Scalar identity keys (linkedid, uniqueid, accountcode, …) keep the
        /// first value instead of concatenating with newlines. Other multi-valued keys still append.
        /// </remarks>
        public static void Parse (this IDictionary<string, string> source, string key, string value)
        {
            if (source.TryGetValue(key, out string? existingVal))
            {
                // Same value twice (e.g. Linkedid + LinkedID) — do not produce "X\nX"
                if (string.Equals(existingVal, value, StringComparison.Ordinal))
                    return;

                // Scalar channel/call identity fields must stay single-valued
                if (IsScalarAmiKey(key))
                    return; // keep first

                source[key] = string.Concat(existingVal, LINE_SEPARATOR, value);
            }
            else
            {
                source[key] = value;
            }
        }

        /// <summary>
        /// AMI keys that should never become multi-line concatenated bags.
        /// </summary>
        internal static bool IsScalarAmiKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            switch (key.ToLowerInvariant())
            {
                case "linkedid":
                case "uniqueid":
                case "channel":
                case "accountcode":
                case "caller":
                case "callee":
                case "calleridnum":
                case "calleridname":
                case "connectedlinenum":
                case "connectedlinename":
                case "exten":
                case "context":
                case "priority":
                case "userevent":
                case "event":
                case "mixmonitorid":
                case "peerstoring":
                case "calldirection":
                case "callduration":
                case "callstarttimegmt":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// If a value was already multi-line joined, return the first non-empty segment.
        /// </summary>
        public static string FirstScalar(string? value)
        {
            if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
            if (value.IndexOf('\n') < 0 && value.IndexOf('\r') < 0)
                return value.Trim();

            var parts = value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0].Trim() : value.Trim();
        }
    }
}
