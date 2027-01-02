using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// One word in the Comms Matrix. The network never sends this text, only the word's position in
    /// <see cref="ShipCommsKeywordCatalog"/> as one byte.
    /// </summary>
    [Serializable]
    public struct ShipCommsKeyword
    {
        /// <summary>Text on the button and on the chip above the ship, such as "Attack" or "GG".</summary>
        public string label;

        /// <summary>Which row of the card the word sits in.</summary>
        public ShipCommsKeywordCategory category;
    }

    /// <summary>The rows of the Comms Matrix card. Only the card uses this. Messages do not carry it.</summary>
    public enum ShipCommsKeywordCategory : byte
    {
        /// <summary>
        /// The seven things a team can be told to do. Only a commander can start a sentence with one of
        /// these. Anyone can use them after a Who word, as in "Enemy Attack Planet".
        /// </summary>
        Order = 0,

        /// <summary>People: Me, You, Ally, Enemy.</summary>
        Who = 1,

        /// <summary>Quick replies: Yes, Help, Thanks, GG.</summary>
        Talk = 2,

        /// <summary>Places and things: Here, Planet, Gems.</summary>
        Where = 3,

        /// <summary>A team's color name. Shown in the Who row, and only for teams still in the match.</summary>
        TeamColor = 4,
    }

    /// <summary>
    /// Every word the Comms Matrix can say. The card builds its buttons from this list, and the server
    /// checks incoming messages against the same list.
    /// <para>
    /// [UNITY] ScriptableObject: a data asset you can edit in the Inspector. It lives in
    /// <c>Assets/Resources/ShipCommsKeywordCatalog.asset</c>, so the game and the Linux server can both
    /// load it by name. If the asset is missing, <see cref="BuiltInKeywords"/> is used instead.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] The list is short on purpose. It once had 68 words and new players could not find
    /// the one they needed. Before adding a word, check that no word here already says it: "Defend"
    /// covers hold, cover and wait, and "Enemy Here" covers incoming.
    /// </para>
    /// <para>
    /// [NETCODE] A message stores positions, so the browser game and the server must have the same
    /// list. Release both together after changing it. Code also looks words up by their text
    /// (<see cref="ShipCommsMeaning"/>), so renaming a word here means renaming it there.
    /// </para>
    /// </summary>
    [CreateAssetMenu(
        fileName = "ShipCommsKeywordCatalog",
        menuName = "Titan Orbit/Ship Comms Keyword Catalog",
        order = 70)]
    public class ShipCommsKeywordCatalog : ScriptableObject
    {
        /// <summary>[UNITY] Name used with Resources.Load, without the folder or ".asset".</summary>
        public const string DefaultResourcesName = "ShipCommsKeywordCatalog";

        /// <summary>
        /// Most words in one sentence. Three is enough for "Attack Red Planet" and short enough to read
        /// in the middle of a fight.
        /// </summary>
        public const int MaxSequenceLength = 3;

        /// <summary>The list you edit in the Inspector. When it is too short, the built-in list is used.</summary>
        [Tooltip("Comms Matrix words. Messages store a word's position in this list, so release the browser game and the server together after changing it.")]
        public List<ShipCommsKeyword> keywords = new List<ShipCommsKeyword>();

        /// <summary>The loaded asset, kept so it is only loaded once.</summary>
        static ShipCommsKeywordCatalog s_Cached;

        /// <summary>
        /// The words the game ships with. The asset holds the same rows in the same order.
        /// Color names must match <c>TeamIdExtensions.ToColorName</c>.
        /// </summary>
        public static readonly ShipCommsKeyword[] BuiltInKeywords =
        {
            // --- Orders ---
            Word("Attack", ShipCommsKeywordCategory.Order),
            Word("Capture", ShipCommsKeywordCategory.Order),
            Word("Defend", ShipCommsKeywordCategory.Order),
            Word("Mine", ShipCommsKeywordCategory.Order),
            Word("Upgrade", ShipCommsKeywordCategory.Order),
            Word("Follow", ShipCommsKeywordCategory.Order),
            // --- Who ---
            Word("Me", ShipCommsKeywordCategory.Who),
            Word("You", ShipCommsKeywordCategory.Who),
            Word("Ally", ShipCommsKeywordCategory.Who),
            Word("Enemy", ShipCommsKeywordCategory.Who),
            Word("Red", ShipCommsKeywordCategory.TeamColor),
            Word("Blue", ShipCommsKeywordCategory.TeamColor),
            Word("Green", ShipCommsKeywordCategory.TeamColor),
            Word("Orange", ShipCommsKeywordCategory.TeamColor),
            Word("Purple", ShipCommsKeywordCategory.TeamColor),
            // --- Where ---
            Word("Here", ShipCommsKeywordCategory.Where),
            Word("Planet", ShipCommsKeywordCategory.Where),
            Word("Moon", ShipCommsKeywordCategory.Where),
            Word("Gems", ShipCommsKeywordCategory.Where),
            Word("Troops", ShipCommsKeywordCategory.Where),
            Word("Titan", ShipCommsKeywordCategory.Where),
            // --- Talk ---
            Word("Yes", ShipCommsKeywordCategory.Talk),
            Word("No", ShipCommsKeywordCategory.Talk),
            Word("Help", ShipCommsKeywordCategory.Talk),
            Word("Thanks", ShipCommsKeywordCategory.Talk),
            Word("Sorry", ShipCommsKeywordCategory.Talk),
            Word("GG", ShipCommsKeywordCategory.Talk),
            Word("?", ShipCommsKeywordCategory.Talk),
            // --- Added later ---
            // New words go last, whatever row they belong to. Saved sentences store positions, so a
            // word in the middle would change what they say.
            Word("Turret", ShipCommsKeywordCategory.Where),
            Word("Regroup", ShipCommsKeywordCategory.Order),
        };

        /// <summary>Shorthand that keeps the table above readable.</summary>
        static ShipCommsKeyword Word(string label, ShipCommsKeywordCategory category) =>
            new ShipCommsKeyword { label = label, category = category };

        /// <summary>
        /// [UNITY] With Domain Reload off, static fields keep their value between Play sessions. This
        /// forgets the loaded asset, so the next Play picks up your edits.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode() => s_Cached = null;

        /// <summary>Loads the word list once and returns it. Never null. Also works on the dedicated server.</summary>
        public static ShipCommsKeywordCatalog LoadDefault()
        {
            if (s_Cached != null)
                return s_Cached;

            s_Cached = Resources.Load<ShipCommsKeywordCatalog>(DefaultResourcesName);
            if (s_Cached != null && s_Cached.keywords != null && s_Cached.keywords.Count >= BuiltInKeywords.Length)
                return s_Cached;

            // --- Fallback ---
            // Without this, a build that lost the asset would reject every message.
            s_Cached = CreateInstance<ShipCommsKeywordCatalog>();
            s_Cached.keywords = new List<ShipCommsKeyword>(BuiltInKeywords);
            return s_Cached;
        }

        /// <summary>The words in use, in message order. Never null or empty.</summary>
        public IReadOnlyList<ShipCommsKeyword> GetEffectiveKeywords()
        {
            if (keywords != null && keywords.Count > 0)
                return keywords;
            return BuiltInKeywords;
        }

        /// <summary>How many words there are.</summary>
        public int Count => GetEffectiveKeywords().Count;

        /// <summary>Finds a word's position from its text. Upper and lower case count as the same.</summary>
        /// <param name="label">Text to look for, such as "Here".</param>
        /// <param name="index">Its position when found, otherwise 0.</param>
        public bool TryGetIndex(string label, out byte index)
        {
            index = 0;
            if (string.IsNullOrWhiteSpace(label))
                return false;

            IReadOnlyList<ShipCommsKeyword> list = GetEffectiveKeywords();
            for (int i = 0; i < list.Count; i++)
            {
                if (!string.Equals(list[i].label, label, StringComparison.OrdinalIgnoreCase))
                    continue;
                index = (byte)i;
                return true;
            }

            return false;
        }

        /// <summary>Finds a word's text from its position. False when a message holds an unknown number.</summary>
        /// <param name="index">Position from a message.</param>
        /// <param name="label">The text, or an empty string.</param>
        public bool TryGetLabel(byte index, out string label)
        {
            IReadOnlyList<ShipCommsKeyword> list = GetEffectiveKeywords();
            label = index < list.Count ? list[index].label : string.Empty;
            if (!string.IsNullOrWhiteSpace(label))
                return true;
            label = string.Empty;
            return false;
        }

        /// <summary>
        /// True when a message can be read: one to three words, all of them on the list. Slots after
        /// <paramref name="count"/> are not looked at.
        /// </summary>
        public bool IsValidSequence(byte count, byte k0, byte k1, byte k2)
        {
            if (count < 1 || count > MaxSequenceLength)
                return false;
            return k0 < Count && (count < 2 || k1 < Count) && (count < 3 || k2 < Count);
        }
    }
}
