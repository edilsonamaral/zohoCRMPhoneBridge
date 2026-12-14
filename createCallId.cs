using System;
using System. Linq;
using System.Security.Cryptography;
using System.Text;
using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Generates reversible API call IDs from Asterisk LinkedIDs.  
    /// Each call gets a unique ID even with the same LinkedID.
    /// </summary>
    public static class ApiCallIdGenerator
    {
        // Use alphanumeric characters (excluding similar-looking ones for clarity)
        private const string Base62Alphabet = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz";
        
        /// <summary>
        /// Generates a unique 32-character reversible API call ID from the current call's LinkedID.
        /// Prefer passing <paramref name="linkedId"/> explicitly — AsyncLocal is only a fallback and
        /// is often empty on AMI/UserEvent threads.
        /// Format: {linkedId_base62}{timestamp_base62}{random_base62}
        /// </summary>
        public static string Generate(string? linkedId = null)
        {
            if (string.IsNullOrWhiteSpace(linkedId))
                linkedId = Program.PBXPerCallLinkedID.Value;

            if (string.IsNullOrEmpty(linkedId))
            {
                Log.Warning("[ApiCallId] No LinkedID in current context, generating random GUID");
                return Guid.NewGuid().ToString("N").Substring(0, 32).ToUpperInvariant();
            }

            Log.Debug("[ApiCallId] Generating API call ID from LinkedID '{LinkedId}'", linkedId);
            return Encode(linkedId);
        }

        private static string Encode(string linkedId)
        {
            if (string.IsNullOrWhiteSpace(linkedId))
            {
                Log.Warning("[ApiCallId] Empty LinkedID provided, generating random ID");
                return Guid.NewGuid().ToString("N").Substring(0, 32).ToUpperInvariant();
            }

            try
            {
                // Encode LinkedID to base62 (16 chars, padded)
                string linkedIdEncoded = EncodeToBase62(linkedId, 16);
                
                // Add timestamp (8 chars)
                long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string timestampEncoded = EncodeNumberToBase62(timestamp, 8);
                
                // Add random suffix (8 chars)
                string randomSuffix = GenerateRandomBase62(8);
                
                string result = linkedIdEncoded + timestampEncoded + randomSuffix;
                
                Log.Debug("[ApiCallId] Encoded LinkedID '{LinkedId}' -> '{ApiCallId}' (32 chars, unique)", 
                    linkedId, result);
                
                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[ApiCallId] Failed to encode LinkedID '{LinkedId}'", linkedId);
                return Guid.NewGuid().ToString("N").Substring(0, 32).ToUpperInvariant();
            }
        }

        private static string EncodeToBase62(string input, int length)
        {
            // Convert string to bytes
            var bytes = Encoding.UTF8.GetBytes(input);
            
            // Convert bytes to a large number
            var number = new System.Numerics.BigInteger(bytes. Concat(new byte[] { 0 }).ToArray());
            
            // Make it positive
            if (number < 0)
                number = -number;
            
            // Convert to base62
            var result = new StringBuilder();
            var baseValue = new System.Numerics.BigInteger(Base62Alphabet.Length);
            
            while (number > 0)
            {
                var remainder = (int)(number % baseValue);
                result.Insert(0, Base62Alphabet[remainder]);
                number /= baseValue;
            }
            
            // Pad or truncate to desired length
            if (result.Length < length)
            {
                result.Insert(0, new string('0', length - result.Length));
            }
            else if (result.Length > length)
            {
                return result.ToString().Substring(0, length);
            }
            
            return result.ToString();
        }

        private static string EncodeNumberToBase62(long number, int length)
        {
            var result = new StringBuilder();
            var baseValue = Base62Alphabet.Length;
            
            while (number > 0)
            {
                var remainder = (int)(number % baseValue);
                result.Insert(0, Base62Alphabet[remainder]);
                number /= baseValue;
            }
            
            // Pad to desired length
            if (result. Length < length)
            {
                result.Insert(0, new string('0', length - result. Length));
            }
            
            return result.ToString().Substring(0, Math.Min(length, result.Length));
        }

        private static string GenerateRandomBase62(int length)
        {
            var result = new StringBuilder(length);
            var random = new Random();
            
            for (int i = 0; i < length; i++)
            {
                result.Append(Base62Alphabet[random.Next(Base62Alphabet.Length)]);
            }
            
            return result.ToString();
        }
    }
}
