using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace TitanOrbit.Core
{
    /// <summary>
    /// The player's own short list of sentences to say again, shown as the SEND AGAIN column of the
    /// Comms Matrix.
    /// <para>
    /// [TITAN-ORBIT] A sentence <b>keeps its number</b>. Sending it again does not move it, and a new
    /// sentence takes the number that has gone unused the longest. That way "hold C and press 3" stays
    /// the same sentence all match and fingers can learn it. A newest-first list would shuffle the
    /// numbers after every message.
    /// </para>
    /// <para>
    /// [UNITY] The words are saved in PlayerPrefs, a small key/value store on the player's own
    /// machine, so the list is still there next match. Places on the map are not saved, because the
    /// next match has a different map. Never sent over the network.
    /// </para>
    /// </summary>
    public static class ShipCommsHistory
    {
        /// <summary>[UNITY] PlayerPrefs key for the saved list.</summary>
        public const string HistoryPrefsKey = "TitanOrbit.ShipComms.History";

        /// <summary>How many sentences are kept. One number key each, and few enough to read at a glance.</summary>
        public const int Slots = 5;

        /// <summary>
        /// Format of the saved text. Raise it when the format or the word list changes, so an old save
        /// is dropped instead of showing the wrong words. 2 = three words from the short word list.
        /// </summary>
        const int PersistVersion = 2;

        /// <summary>One sentence of up to three words, plus the place it was about in this match.</summary>
        public struct Sentence
        {
            /// <summary>How many words it has. 0 means this number is empty.</summary>
            public byte Count;

            /// <summary>First word, as a position in the word list.</summary>
            public byte K0;

            /// <summary>Second word.</summary>
            public byte K1;

            /// <summary>Third word.</summary>
            public byte K2;

            /// <summary>True when the player clicked the map for "Here".</summary>
            public bool HasPlace;

            /// <summary>That spot in the world.</summary>
            public Vector3 Place;

            /// <summary>Planet that was clicked, or 0 for an empty spot.</summary>
            public int PlanetId;

            /// <summary>Grows with every message, so the smallest number is the one unused the longest.</summary>
            public int LastUsed;

            /// <summary>True when both say the same words. The place does not matter.</summary>
            public bool SameWords(in Sentence other) =>
                Count == other.Count && K0 == other.K0
                && (Count < 2 || K1 == other.K1) && (Count < 3 || K2 == other.K2);
        }

        static readonly Sentence[] s_Slots = new Sentence[Slots];
        static string s_PrefsKey = HistoryPrefsKey;
        static bool s_Loaded;
        static int s_Clock;

        /// <summary>Goes up whenever the list changes, so the card knows when to repaint it.</summary>
        public static int Version { get; private set; }

        /// <summary>
        /// [UNITY] With Domain Reload off, static fields keep their value between Play sessions. Start
        /// clean, then the first read loads the save.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            s_PrefsKey = HistoryPrefsKey;
            Unload();
        }

        /// <summary>
        /// Uses another save key. Two test players on one PC share PlayerPrefs, so each needs its own.
        /// </summary>
        /// <param name="prefsKey">Key for this player.</param>
        public static void BindPrefsKey(string prefsKey)
        {
            if (string.IsNullOrEmpty(prefsKey))
                return;
            s_PrefsKey = prefsKey;
            Unload();
        }

        /// <summary>Reads one number of the list. False when it is empty.</summary>
        /// <param name="slot">0 for key 1, up to <see cref="Slots"/> minus one.</param>
        /// <param name="sentence">The sentence when there is one.</param>
        public static bool TryGet(int slot, out Sentence sentence)
        {
            EnsureLoaded();
            sentence = slot >= 0 && slot < Slots ? s_Slots[slot] : default;
            return sentence.Count > 0;
        }

        /// <summary>
        /// Remembers a sentence that was just sent. One that is already listed keeps its number and
        /// takes over the newest place. A new one takes an empty number, or the one unused the longest.
        /// </summary>
        public static void Record(Sentence sentence)
        {
            if (sentence.Count < 1)
                return;

            EnsureLoaded();
            int target = 0;
            for (int i = 0; i < Slots; i++)
            {
                if (s_Slots[i].Count > 0 && s_Slots[i].SameWords(sentence))
                {
                    target = i;
                    break;
                }

                // An empty number has LastUsed 0, so it is always picked before a used one.
                if (s_Slots[i].LastUsed < s_Slots[target].LastUsed)
                    target = i;
            }

            sentence.LastUsed = ++s_Clock;
            s_Slots[target] = sentence;
            Version++;
            Save();
        }

        /// <summary>
        /// Fills an empty list with useful first sentences, so the column helps a new player from the
        /// first minute. Does nothing when the player already has a list.
        /// </summary>
        /// <param name="starters">Sentences in the order of their numbers.</param>
        public static void SeedIfEmpty(IReadOnlyList<Sentence> starters)
        {
            EnsureLoaded();
            for (int i = 0; i < Slots; i++)
            {
                if (s_Slots[i].Count > 0)
                    return;
            }

            // The last one gets the lowest number, so it is the first to make room for a real message.
            int count = Mathf.Min(starters.Count, Slots);
            for (int i = 0; i < count; i++)
            {
                s_Slots[i] = starters[i];
                s_Slots[i].LastUsed = count - i;
            }

            s_Clock = count;
            Version++;
        }

        /// <summary>
        /// Forgets the places but keeps the words. Called when a match starts or ends, because the old
        /// planets and map spots mean nothing on a new map.
        /// </summary>
        public static void ForgetPlaces()
        {
            for (int i = 0; i < Slots; i++)
            {
                s_Slots[i].HasPlace = false;
                s_Slots[i].PlanetId = 0;
            }

            Version++;
        }

        /// <summary>Empties the list in memory. The save on disk stays, and the next read loads it.</summary>
        static void Unload()
        {
            for (int i = 0; i < Slots; i++)
                s_Slots[i] = default;
            s_Clock = 0;
            s_Loaded = false;
            Version++;
        }

        /// <summary>Loads the save the first time the list is needed.</summary>
        static void EnsureLoaded()
        {
            if (s_Loaded)
                return;
            s_Loaded = true;

            // --- Read the save ---
            // First line: format number. Then one line per number: "count word word word lastUsed".
            string[] lines = PlayerPrefs.GetString(s_PrefsKey, string.Empty).Split('\n');
            if (!int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int version)
                || version != PersistVersion)
                return;

            for (int i = 1; i < lines.Length && i <= Slots; i++)
            {
                string[] parts = lines[i].Split(' ');
                if (parts.Length != 5
                    || !byte.TryParse(parts[0], out byte count) || count < 1 || count > 3
                    || !byte.TryParse(parts[1], out byte k0)
                    || !byte.TryParse(parts[2], out byte k1)
                    || !byte.TryParse(parts[3], out byte k2)
                    || !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int used))
                    continue;
                s_Slots[i - 1] = new Sentence { Count = count, K0 = k0, K1 = k1, K2 = k2, LastUsed = used };
                s_Clock = Mathf.Max(s_Clock, used);
            }
        }

        /// <summary>Writes the words to PlayerPrefs. Runs once per message sent, never every frame.</summary>
        static void Save()
        {
            var text = new StringBuilder(96);
            text.Append(PersistVersion);
            for (int i = 0; i < Slots; i++)
            {
                Sentence s = s_Slots[i];
                text.Append('\n').Append(s.Count).Append(' ').Append(s.K0).Append(' ').Append(s.K1)
                    .Append(' ').Append(s.K2).Append(' ')
                    .Append(s.LastUsed.ToString(CultureInfo.InvariantCulture));
            }

            PlayerPrefs.SetString(s_PrefsKey, text.ToString());
            PlayerPrefs.Save();
        }
    }
}
