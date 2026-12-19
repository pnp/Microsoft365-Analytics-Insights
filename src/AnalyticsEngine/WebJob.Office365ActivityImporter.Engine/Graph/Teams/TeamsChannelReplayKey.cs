using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Teams
{
    internal static class TeamsChannelReplayKey
    {
        internal static string Message(string parentId, string messageId)
            => Hash(parentId, messageId, null, null, default);

        internal static string Reaction(string parentId, string messageId, string actorId, string reactionType, DateTimeOffset created)
            => Hash(parentId, messageId, Guid.TryParse(actorId, out var actor) ? actor.ToString("D") : actorId, reactionType, created);

        private static string Hash(string parentId, string messageId, string actorId, string reactionType, DateTimeOffset created)
        {
            if (string.IsNullOrEmpty(messageId))
                throw new InvalidOperationException("A Teams channel activity item has no source message identity.");

            using (var hash = SHA256.Create())
            using (var data = new MemoryStream())
            using (var writer = new BinaryWriter(data, Encoding.UTF8))
            {
                // Length-prefixed Graph IDs: a reply ID is only unique within its thread. Reactions have
                // no Graph ID; a later application by the same user is distinct from a retry of the same one.
                writer.Write(actorId == null ? (byte)1 : (byte)2);
                writer.Write(parentId ?? string.Empty);
                writer.Write(messageId);
                if (actorId != null)
                {
                    writer.Write(actorId);
                    writer.Write(reactionType ?? string.Empty);
                    writer.Write(created.UtcDateTime.Ticks);
                }
                return ToHex(hash.ComputeHash(data.GetBuffer(), 0, (int)data.Length));
            }
        }

        internal static string ToHex(byte[] key) => BitConverter.ToString(key).Replace("-", "");
    }
}
