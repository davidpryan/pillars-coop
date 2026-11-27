// Shared Control - a couch/stream co-op helper for Pillars of Eternity II: Deadfire.
//
// The game stays single-player. This plugin splits the party between 2-4 "seats"
// (players). Whoever holds the active seat can only select - and therefore only
// command - their own characters. Players hand control over with a hotkey.
// Pair it with Steam Remote Play Together or Parsec so a friend can send input.
//
// Requires BepInEx 5.4.x (x64). Everything is done in memory; saves are untouched.

using System;
using System.Collections.Generic;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Game;
using HarmonyLib;
using Onyx;
using UnityEngine;

namespace SharedControl
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class SharedControlPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "sharedcontrol.deadfire";
        public const string PluginName = "Shared Control";
        public const string PluginVersion = "0.3.0";

        public const int MaxSeats = 4;

        internal static ManualLogSource Log;

        // ---- config -------------------------------------------------------
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<int> SeatCount;
        internal static ConfigEntry<bool> EnforceOutsideCombat;
        internal static ConfigEntry<bool> SelectOwnOnSwitch;
        internal static ConfigEntry<bool> FollowTurnOrder;
        internal static ConfigEntry<bool> ShowBanner;
        internal static ConfigEntry<int> BannerOffsetY;
        internal static ConfigEntry<string> AssignmentData;
        internal static readonly ConfigEntry<string>[] PlayerNames = new ConfigEntry<string>[MaxSeats];
        internal static readonly ConfigEntry<KeyCode>[] SeatKeys = new ConfigEntry<KeyCode>[MaxSeats];
        internal static ConfigEntry<KeyCode> EveryoneKey;
        internal static ConfigEntry<KeyCode> NextSeatKey;
        internal static ConfigEntry<KeyCode> PanelKey;

        // ---- state --------------------------------------------------------
        /// <summary>0 = everyone (no restriction), 1..SeatCount = that player.</summary>
        internal static int ActiveSeat;

        // character name -> seat (0 / missing = shared)
        private static readonly Dictionary<string, int> Assignments = new Dictionary<string, int>();
        // PartyMember instance id -> seat, rebuilt every couple of seconds
        private static readonly Dictionary<int, int> SeatCache = new Dictionary<int, int>();
        private static float s_cacheClearAt;
        private static bool s_applyingSeat;
        // what each seat had selected when it last gave up control (index 0 = everyone)
        private static readonly List<PartyMember>[] Remembered = new List<PartyMember>[MaxSeats + 1];
        private static float s_flashUntil;
        private static AIController s_lastTurnActor;

        internal static readonly Color[] SeatColors =
        {
            new Color(0.85f, 0.85f, 0.85f), // everyone
            new Color(0.35f, 0.70f, 1.00f), // seat 1
            new Color(1.00f, 0.60f, 0.25f), // seat 2
            new Color(0.50f, 0.90f, 0.45f), // seat 3
            new Color(0.95f, 0.45f, 0.85f), // seat 4
        };

        // ---- GUI ----------------------------------------------------------
        private bool m_panelOpen;
        private Rect m_panelRect = new Rect(40f, 90f, 680f, 100f);
        private GUIStyle m_bannerStyle;
        private GUIStyle m_flashStyle;
        private Texture2D m_bannerBackground;
        private const int PanelWindowId = 0x5C0A91;

        private void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "Master switch. When off the game behaves exactly as without the mod.");
            SeatCount = Config.Bind("General", "SeatCount", 2,
                new ConfigDescription("How many players share the party.", new AcceptableValueRange<int>(2, MaxSeats)));
            EnforceOutsideCombat = Config.Bind("General", "EnforceOutsideCombat", true,
                "If false, selection is only restricted while in combat; exploring is a free-for-all.");
            SelectOwnOnSwitch = Config.Bind("General", "SelectOwnOnSwitch", true,
                "When a player takes control, automatically select all of that player's characters.");
            FollowTurnOrder = Config.Bind("General", "FollowTurnOrder", true,
                "Turn-based mode only: control passes automatically to the owner of the character whose turn it is.");
            ShowBanner = Config.Bind("Display", "ShowBanner", true,
                "Show who currently has control at the top of the screen.");
            BannerOffsetY = Config.Bind("Display", "BannerOffsetY", 6,
                "Distance of the banner from the top of the screen (in 1080p pixels).");
            AssignmentData = Config.Bind("Party", "Assignments", "",
                "Who owns which character, as Name=Seat pairs separated by '|'. Edit in game with the panel instead.");

            KeyCode[] defaultKeys = { KeyCode.F9, KeyCode.F10, KeyCode.F11, KeyCode.None };
            for (int i = 0; i < MaxSeats; i++)
            {
                PlayerNames[i] = Config.Bind("Players", "Player" + (i + 1) + "Name", "Player " + (i + 1),
                    "Display name for player " + (i + 1) + ".");
                SeatKeys[i] = Config.Bind("Hotkeys", "Player" + (i + 1) + "TakeControl", defaultKeys[i],
                    "Player " + (i + 1) + " presses this to take control.");
            }
            EveryoneKey = Config.Bind("Hotkeys", "Everyone", KeyCode.F6,
                "Lifts the restriction and selects the whole party (handy for travelling).");
            NextSeatKey = Config.Bind("Hotkeys", "NextPlayer", KeyCode.None,
                "Passes control to the next player. Unbound by default.");
            PanelKey = Config.Bind("Hotkeys", "AssignmentPanel", KeyCode.F7,
                "Opens the panel where characters are assigned to players.");

            RemotePointers.Bind(Config);

            LoadAssignments();
            AssignmentData.SettingChanged += delegate { LoadAssignments(); };

            // Some games destroy every object when a scene loads, which would silently
            // stop this plugin. The same protection BepInEx offers as HideManagerGameObject.
            try
            {
                gameObject.hideFlags = HideFlags.HideAndDontSave;
            }
            catch (Exception)
            {
            }

            Compatibility.Check();
            if (!Compatibility.Ok)
            {
                // Stay inert instead of failing in the middle of play. The setting in the
                // config file is left alone, so the mod comes back by itself on a build it supports.
                Log.LogError(PluginName + " " + PluginVersion + " is switched off: " + Compatibility.Problem);
                return;
            }
            try
            {
                new Harmony(PluginGuid).PatchAll(typeof(SharedControlPlugin).Assembly);
                Log.LogInfo(PluginName + " " + PluginVersion + " loaded. Selection filter is active.");
            }
            catch (Exception e)
            {
                Compatibility.Fail("could not patch the game (" + e.Message + ")");
                Log.LogError("Could not patch the game - this game version may not be supported.\n" + e);
            }
        }

        internal static void ForgetSelections()
        {
            for (int i = 0; i < Remembered.Length; i++)
            {
                Remembered[i] = null;
            }
        }

        internal static bool SeatHasAssignment(int seat)
        {
            return Assignments.ContainsValue(seat);
        }

        /// <summary>Test hook: assignments that live only in memory (never written to the config).</summary>
        internal static Dictionary<string, int> SwapAssignmentsForTest(Dictionary<string, int> replacement)
        {
            Dictionary<string, int> old = new Dictionary<string, int>(Assignments);
            Assignments.Clear();
            foreach (KeyValuePair<string, int> pair in replacement)
            {
                Assignments[pair.Key] = pair.Value;
            }
            SeatCache.Clear();
            return old;
        }

        // ==================================================================
        //  Ownership
        // ==================================================================

        private static void LoadAssignments()
        {
            Assignments.Clear();
            SeatCache.Clear();
            string data = AssignmentData.Value;
            if (string.IsNullOrEmpty(data))
            {
                return;
            }
            string[] pairs = data.Split('|');
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].LastIndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                int seat;
                if (int.TryParse(pairs[i].Substring(eq + 1), out seat) && seat >= 1 && seat <= MaxSeats)
                {
                    Assignments[pairs[i].Substring(0, eq)] = seat;
                }
            }
        }

        private static void SaveAssignments()
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, int> pair in Assignments)
            {
                if (sb.Length > 0)
                {
                    sb.Append('|');
                }
                sb.Append(pair.Key).Append('=').Append(pair.Value);
            }
            AssignmentData.Value = sb.ToString(); // triggers LoadAssignments through SettingChanged
        }

        private static string CleanName(string name)
        {
            return string.IsNullOrEmpty(name) ? "?" : name.Replace("|", "/").Replace("=", "-");
        }

        internal static string NameOf(PartyMember member)
        {
            return CleanName(CharacterStatsUtility.Name(member.gameObject));
        }

        private static void Assign(string characterName, int seat)
        {
            if (seat <= 0)
            {
                Assignments.Remove(characterName);
            }
            else
            {
                Assignments[characterName] = seat;
            }
            SaveAssignments();
        }

        /// <summary>
        /// Pets, animal companions and summons belong to whoever owns their master.
        /// Returns null when no master can be found (the creature is then shared).
        /// </summary>
        private static PartyMember ResolvePrimary(PartyManager manager, PartyMember member)
        {
            if (member.IsPrimaryPartyMember())
            {
                return member;
            }

            List<PartyMember> primaries = manager.GetActivePrimaryPartyMembers();

            PartyMemberData data = member.PartyMemberData;
            if (data != null && data.MasterReferenceGuid != Guid.Empty)
            {
                for (int i = 0; i < primaries.Count; i++)
                {
                    PartyMember candidate = primaries[i];
                    if (candidate != null && candidate.PartyMemberData != null &&
                        candidate.PartyMemberData.PartyMemberReferenceGuid == data.MasterReferenceGuid)
                    {
                        return candidate;
                    }
                }
            }

            SummonedCharacter summon = member.GetComponent<SummonedCharacter>();
            if (summon != null)
            {
                GameObject summoner = summon.Summoner.GameObject;
                if (summoner != null)
                {
                    PartyMember master = summoner.GetComponent<PartyMember>();
                    if (master != null && master != member && master.IsPrimaryPartyMember())
                    {
                        return master;
                    }
                }
            }
            return null;
        }

        /// <summary>0 = shared between everyone, otherwise the owning seat.</summary>
        internal static int GetOwnerSeat(PartyManager manager, PartyMember member)
        {
            int id = member.GetInstanceID();
            int seat;
            if (SeatCache.TryGetValue(id, out seat))
            {
                return seat;
            }

            seat = 0;
            try
            {
                PartyMember primary = ResolvePrimary(manager, member);
                if (primary != null)
                {
                    int assigned;
                    if (Assignments.TryGetValue(NameOf(primary), out assigned) && assigned <= SeatCount.Value)
                    {
                        seat = assigned;
                    }
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not work out who owns a party member: " + e.Message);
            }
            SeatCache[id] = seat;
            return seat;
        }

        private static bool SeatHasControllableMember(PartyManager manager, int seat)
        {
            List<PartyMember> primaries = manager.GetActivePrimaryPartyMembers();
            for (int i = 0; i < primaries.Count; i++)
            {
                PartyMember member = primaries[i];
                if (member != null && member.IsControllable && GetOwnerSeat(manager, member) == seat)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool InTurnBasedCombat()
        {
            return TacticalModeManager.IsTacticalModeEnabled && TacticalModeManager.IsInTacticalCombat();
        }

        /// <summary>The one rule of the mod: may the active seat select this character?</summary>
        internal static bool MaySelect(PartyManager manager, PartyMember member)
        {
            if (!Enabled.Value || ActiveSeat == 0 || member == null || manager == null)
            {
                return true;
            }
            if (GameState.IsLoading || Cutscene.CutsceneActive)
            {
                return true; // scripted scenes select whoever they need
            }
            // Turn-based combat already limits you to the acting character and selects
            // it by itself, so the filter stays out of the way there.
            if (InTurnBasedCombat())
            {
                return true;
            }
            if (!EnforceOutsideCombat.Value && !GameState.InCombat)
            {
                return true;
            }

            int owner = GetOwnerSeat(manager, member);
            if (owner == 0 || owner == ActiveSeat)
            {
                return true;
            }
            // Safety net: a player with nobody left standing (or nobody assigned)
            // must never leave the game with nothing selectable.
            return !SeatHasControllableMember(manager, ActiveSeat);
        }

        // ==================================================================
        //  Seats
        // ==================================================================

        internal static string SeatLabel(int seat)
        {
            if (seat <= 0)
            {
                return "Everyone";
            }
            string name = PlayerNames[seat - 1].Value;
            return string.IsNullOrEmpty(name) ? "Player " + seat : name;
        }

        /// <summary>
        /// Gives control to a seat. Each seat keeps its own selection: what it had
        /// selected when it last gave up control comes back when it takes over again.
        /// </summary>
        internal static void SetSeat(int seat, bool announce)
        {
            if (seat < 0 || seat > SeatCount.Value)
            {
                return;
            }
            bool sameSeat = seat == ActiveSeat;
            if (sameSeat)
            {
                Remembered[seat] = null; // pressing your own key again = "select all of mine"
            }
            else
            {
                RememberSelection(ActiveSeat);
            }
            ActiveSeat = seat;
            if (announce)
            {
                s_flashUntil = Time.unscaledTime + 2.5f;
            }
            ApplySeatToSelection();
        }

        private static void RememberSelection(int seat)
        {
            try
            {
                if (seat < 0 || seat > MaxSeats || GameState.IsLoading || InTurnBasedCombat())
                {
                    return;
                }
                PartyManager manager = SingletonBehavior<PartyManager>.Instance;
                if (manager != null)
                {
                    Remembered[seat] = new List<PartyMember>(manager.GetSelectedPartyMembers());
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not remember the selection: " + e.Message);
            }
        }

        /// <summary>Restores the active seat's own selection, or selects all of its characters.</summary>
        private static void ApplySeatToSelection()
        {
            if (!Enabled.Value || GameState.IsLoading || InTurnBasedCombat())
            {
                return;
            }
            PartyManager manager = SingletonBehavior<PartyManager>.Instance;
            if (manager == null)
            {
                return;
            }

            s_applyingSeat = true;
            try
            {
                // 1. What should end up selected?
                List<PartyMember> wanted = new List<PartyMember>();
                List<PartyMember> remembered = Remembered[ActiveSeat];
                if (remembered != null)
                {
                    for (int i = 0; i < remembered.Count; i++)
                    {
                        PartyMember member = remembered[i];
                        if (member != null && manager.IsActivePartyMember(member) && member.IsControllable && MaySelect(manager, member))
                        {
                            wanted.Add(member);
                        }
                    }
                }
                if (wanted.Count == 0 && SelectOwnOnSwitch.Value)
                {
                    List<PartyMember> primaries = manager.GetActivePrimaryPartyMembers();
                    for (int i = 0; i < primaries.Count; i++)
                    {
                        PartyMember member = primaries[i];
                        if (member != null && (ActiveSeat == 0 || GetOwnerSeat(manager, member) == ActiveSeat))
                        {
                            wanted.Add(member);
                        }
                    }
                }

                // 2. Drop what the seat may not control (and, when we know what it wants, everything else).
                List<PartyMember> selected = new List<PartyMember>(manager.GetSelectedPartyMembers());
                for (int i = 0; i < selected.Count; i++)
                {
                    PartyMember member = selected[i];
                    if (!MaySelect(manager, member) || (wanted.Count > 0 && !wanted.Contains(member)))
                    {
                        manager.DeselectPartyMember(member);
                    }
                }

                // 3. Select it.
                for (int i = 0; i < wanted.Count; i++)
                {
                    manager.SelectPartyMember(wanted[i]);
                }
                manager.EnsurePartyMemberSelected();
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not update the selection after a seat change: " + e.Message);
            }
            finally
            {
                s_applyingSeat = false;
            }
        }

        /// <summary>Turn-based mode: the seat owning the acting character, or 0.</summary>
        internal static int CurrentTurnOwnerSeat()
        {
            TacticalModeManager tactical = SingletonBehavior<TacticalModeManager>.Instance;
            PartyManager manager = SingletonBehavior<PartyManager>.Instance;
            if (tactical == null || manager == null)
            {
                return 0;
            }
            AIController actor = tactical.WhoseTurn;
            if (actor == null)
            {
                return 0;
            }
            PartyMember member = actor.GetComponent<PartyMember>();
            return member == null ? 0 : GetOwnerSeat(manager, member);
        }

        private static void FollowTurnBasedActor()
        {
            if (!FollowTurnOrder.Value || !InTurnBasedCombat())
            {
                s_lastTurnActor = null;
                return;
            }
            TacticalModeManager tactical = SingletonBehavior<TacticalModeManager>.Instance;
            PartyManager manager = SingletonBehavior<PartyManager>.Instance;
            if (tactical == null || manager == null)
            {
                return;
            }
            AIController actor = tactical.WhoseTurn;
            if (actor == s_lastTurnActor)
            {
                return;
            }
            s_lastTurnActor = actor;
            if (actor == null)
            {
                return;
            }
            PartyMember member = actor.GetComponent<PartyMember>();
            if (member == null)
            {
                return; // an enemy's turn: leave the banner alone
            }
            int owner = GetOwnerSeat(manager, member);
            if (owner != 0 && owner != ActiveSeat)
            {
                ActiveSeat = owner;
                s_flashUntil = Time.unscaledTime + 2.5f;
            }
        }

        private void Update()
        {
            if (Input.GetKeyDown(PanelKey.Value) && PanelKey.Value != KeyCode.None)
            {
                m_panelOpen = !m_panelOpen;
                if (!m_panelOpen)
                {
                    SelfTest.PanelClosed();
                }
            }
            if (!Enabled.Value || !Compatibility.Ok)
            {
                RemotePointers.Shutdown();
                return;
            }
            if (GameState.IsLoading)
            {
                for (int i = 0; i < Remembered.Length; i++)
                {
                    Remembered[i] = null; // characters may not survive a load
                }
            }

            if (Time.unscaledTime >= s_cacheClearAt)
            {
                SeatCache.Clear();
                s_cacheClearAt = Time.unscaledTime + 2f;
            }
            if (ActiveSeat > SeatCount.Value)
            {
                ActiveSeat = 0;
            }
            bool inGame = GameState.IsInGameSession && !GameState.IsLoading;
            try
            {
                RemotePointers.Tick(inGame);
                SelfTest.Tick(inGame);
            }
            catch (Exception e)
            {
                Log.LogWarning("Remote pointers failed this frame: " + e.Message);
            }
            if (!inGame)
            {
                return;
            }

            try
            {
                for (int i = 0; i < SeatCount.Value; i++)
                {
                    KeyCode key = SeatKeys[i].Value;
                    if (key != KeyCode.None && Input.GetKeyDown(key))
                    {
                        SetSeat(i + 1, true);
                    }
                }
                if (EveryoneKey.Value != KeyCode.None && Input.GetKeyDown(EveryoneKey.Value))
                {
                    SetSeat(0, true);
                }
                if (NextSeatKey.Value != KeyCode.None && Input.GetKeyDown(NextSeatKey.Value))
                {
                    SetSeat(ActiveSeat >= SeatCount.Value ? 1 : ActiveSeat + 1, true);
                }
                FollowTurnBasedActor();
            }
            catch (Exception e)
            {
                Log.LogWarning("Update failed: " + e.Message);
            }
        }

        // ==================================================================
        //  Harmony: every selection in the game ends up in this one method
        //  (clicks, drag-select, portraits, number keys, select-all).
        // ==================================================================

        [HarmonyPatch(typeof(PartyManager), "SelectPartyMember", new Type[] { typeof(PartyMember) })]
        private static class SelectPartyMemberPatch
        {
            private static bool Prefix(PartyManager __instance, PartyMember partyMember)
            {
                if (s_applyingSeat)
                {
                    return true;
                }
                try
                {
                    return MaySelect(__instance, partyMember);
                }
                catch (Exception e)
                {
                    Log.LogWarning("Selection check failed, allowing selection: " + e.Message);
                    return true;
                }
            }
        }

        // ==================================================================
        //  GUI (Unity immediate-mode, drawn on top of the game's own UI)
        // ==================================================================

        private void EnsureStyles()
        {
            if (m_bannerStyle != null)
            {
                return;
            }
            m_bannerBackground = new Texture2D(1, 1);
            m_bannerBackground.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.6f));
            m_bannerBackground.Apply();
            m_bannerBackground.hideFlags = HideFlags.HideAndDontSave;

            m_bannerStyle = new GUIStyle(GUI.skin.label);
            m_bannerStyle.alignment = TextAnchor.MiddleCenter;
            m_bannerStyle.fontSize = 16;
            m_bannerStyle.fontStyle = FontStyle.Bold;
            m_bannerStyle.normal.background = m_bannerBackground;

            m_flashStyle = new GUIStyle(m_bannerStyle);
            m_flashStyle.fontSize = 34;
        }

        private void OnGUI()
        {
            if (!Compatibility.Ok && !m_panelOpen)
            {
                return;
            }
            SelfTest.ObserveGuiEvent();
            bool pointers = Enabled.Value && RemotePointers.Active;
            if (!m_panelOpen && !pointers && (!Enabled.Value || !ShowBanner.Value))
            {
                return;
            }
            bool inGame = GameState.IsInGameSession && !GameState.IsLoading;
            if (!inGame && !m_panelOpen)
            {
                return;
            }

            EnsureStyles();

            // Draw as if the screen were 1080 pixels tall so it stays readable at 1440p / 4K.
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Matrix4x4 oldMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            float width = Screen.width / scale;
            float height = Screen.height / scale;

            if (inGame && Enabled.Value && ShowBanner.Value && Compatibility.Ok)
            {
                Color oldColor = GUI.contentColor;
                GUI.contentColor = SeatColors[Mathf.Clamp(ActiveSeat, 0, MaxSeats)];
                string label = ActiveSeat == 0 ? "Control: Everyone" : "Control: " + SeatLabel(ActiveSeat);
                GUI.Label(new Rect(width / 2f - 130f, BannerOffsetY.Value, 260f, 26f), label, m_bannerStyle);
                if (Time.unscaledTime < s_flashUntil)
                {
                    string flash = ActiveSeat == 0 ? "Everyone has control" : SeatLabel(ActiveSeat) + " has control";
                    GUI.Label(new Rect(width / 2f - 320f, height * 0.22f, 640f, 56f), flash, m_flashStyle);
                }
                GUI.contentColor = oldColor;
            }

            if (m_panelOpen)
            {
                m_panelRect = GUILayout.Window(PanelWindowId, m_panelRect, DrawPanel, PluginName + " " + PluginVersion);

                // Stop clicks on the panel from also moving the party underneath it.
                Vector2 mouse = new Vector2(Input.mousePosition.x / scale, (Screen.height - Input.mousePosition.y) / scale);
                if (m_panelRect.Contains(mouse))
                {
                    Input.ResetInputAxes();
                }
            }

            GUI.matrix = oldMatrix;

            if (pointers && inGame && Event.current.type == EventType.Repaint)
            {
                RemotePointers.Draw(SeatColors); // last, so pointers sit on top of everything
            }
        }

        private void OnApplicationQuit()
        {
            RemotePointers.Shutdown();
        }

        private void OnDestroy()
        {
            RemotePointers.Shutdown();
        }

        private void DrawPanel(int id)
        {
            if (!Compatibility.Ok)
            {
                GUILayout.Label("This game build is not supported: " + Compatibility.Problem);
                GUILayout.Label("Details are in BepInEx/LogOutput.log. Nothing in the game is being changed.");
                if (GUILayout.Button("Close"))
                {
                    m_panelOpen = false;
                }
                GUI.DragWindow();
                return;
            }
            Enabled.Value = GUILayout.Toggle(Enabled.Value, " Mod enabled");

            GUILayout.BeginHorizontal();
            GUILayout.Label("Players: " + SeatCount.Value, GUILayout.Width(90f));
            if (GUILayout.Button("-", GUILayout.Width(30f)) && SeatCount.Value > 2)
            {
                SeatCount.Value = SeatCount.Value - 1;
                SeatCache.Clear();
            }
            if (GUILayout.Button("+", GUILayout.Width(30f)) && SeatCount.Value < MaxSeats)
            {
                SeatCount.Value = SeatCount.Value + 1;
                SeatCache.Clear();
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            string[] options = new string[SeatCount.Value + 1];
            options[0] = "Shared";
            for (int i = 1; i < options.Length; i++)
            {
                options[i] = SeatLabel(i);
            }

            GUILayout.Space(6f);
            GUILayout.Label("Who controls whom");

            PartyManager manager = null;
            if (GameState.IsInGameSession && !GameState.IsLoading)
            {
                manager = SingletonBehavior<PartyManager>.Instance;
            }
            if (manager == null)
            {
                GUILayout.Label("Load a save to assign characters.");
            }
            else
            {
                List<PartyMember> primaries = manager.GetActivePrimaryPartyMembers();
                for (int i = 0; i < primaries.Count; i++)
                {
                    PartyMember member = primaries[i];
                    if (member == null)
                    {
                        continue;
                    }
                    string characterName = NameOf(member);
                    int current;
                    if (!Assignments.TryGetValue(characterName, out current) || current > SeatCount.Value)
                    {
                        current = 0;
                    }
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(characterName, GUILayout.Width(150f));
                    int chosen = GUILayout.Toolbar(current, options);
                    GUILayout.EndHorizontal();
                    if (chosen != current)
                    {
                        Assign(characterName, chosen);
                        break; // layout changed; redraw next frame
                    }
                }
            }

            GUILayout.Space(6f);
            EnforceOutsideCombat.Value = GUILayout.Toggle(EnforceOutsideCombat.Value, " Also restrict selection outside combat");
            SelectOwnOnSwitch.Value = GUILayout.Toggle(SelectOwnOnSwitch.Value, " Select a player's characters when they take control");
            FollowTurnOrder.Value = GUILayout.Toggle(FollowTurnOrder.Value, " Turn-based mode: control follows the turn order");
            ShowBanner.Value = GUILayout.Toggle(ShowBanner.Value, " Show the control banner");

            RemotePointers.DrawPanelSection();
            SelfTest.DrawPanelSection(m_panelRect, Mathf.Max(1f, Screen.height / 1080f),
                GameState.IsInGameSession && !GameState.IsLoading);

            GUILayout.Space(6f);
            StringBuilder keys = new StringBuilder("Take control: ");
            for (int i = 0; i < SeatCount.Value; i++)
            {
                keys.Append(SeatLabel(i + 1)).Append(" [").Append(SeatKeys[i].Value).Append("]  ");
            }
            keys.Append("Everyone [").Append(EveryoneKey.Value).Append("]");
            GUILayout.Label(keys.ToString());
            GUILayout.Label("Names and hotkeys: BepInEx/config/" + PluginGuid + ".cfg");

            if (GUILayout.Button("Close") && !SelfTest.Running)
            {
                m_panelOpen = false;
                SelfTest.PanelClosed();
            }
            GUI.DragWindow();
        }
    }
}
