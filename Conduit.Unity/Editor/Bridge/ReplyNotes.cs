#nullable enable

using UnityEditor;

namespace Conduit
{
    /// <summary>Things that an agent should know, but that happened outside its call. The next reply contains them once.</summary>
    static class ReplyNotes
    {
        const string StateKey = "Conduit.ReplyNotes"; // survives script reloads

        internal static void Add(string note)
            => SessionState.SetString(StateKey, Peek() is { Length: > 0 } earlier ? $"{earlier}\n{note}" : note);

        internal static string Take()
        {
            var notes = Peek();
            SessionState.EraseString(StateKey);
            return notes;
        }

        static string Peek() => SessionState.GetString(StateKey, string.Empty);
    }
}
