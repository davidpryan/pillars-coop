// In-game self-test. One button in the F7 panel runs scripted checks inside the real
// game and prints PASS / FAIL / SKIP lines to the panel and the log, so "does it work
// on my PC" has an objective answer instead of a judgement by eye:
//
//   1. the selection rule (the core of the mod) against two real party members
//   2. the network path, with a guest simulated on this PC
//   3. a replayed guest click, aimed at a box in the mod's own panel
//
// Everything it changes (assignments, active player, selection) is put back afterwards.
// Assignments are swapped in memory only and never written to the config file.

using System;
using System.Collections.Generic;
using Game;
using Onyx;
using SharedControl.Net;
using UnityEngine;

namespace SharedControl
{
    internal static class SelfTest
    {
        private enum Step { Idle, Pointer, ClickWait, ClickSend, ClickObserve, Finish }

        private static readonly List<string> s_lines = new List<string>();
        private static Step s_step = Step.Idle;
        private static float s_stepStarted;
        private static PointerLink s_link;
        private static int s_seat;
        private static int s_savedSeat;
        private static bool s_restoreSeat;
        private static Vector2 s_target;          // screen pixels, origin top-left
        private static bool s_haveTarget;
        private static Vector2 s_mouseBefore;
        private static bool s_sawClick;
        private static Vector2 s_clickAt;
        private static float s_listenFrom = float.MaxValue;
        private static int s_pass, s_fail, s_skip;

        internal static bool Running
        {
            get { return s_step != Step.Idle; }
        }

        private static void Report(string verdict, string what)
        {
            if (verdict == "PASS") s_pass++;
            else if (verdict == "FAIL") s_fail++;
            else s_skip++;
            string line = verdict + "  " + what;
            s_lines.Add(line);
            SharedControlPlugin.Log.LogInfo("Self-test: " + line);
        }

        /// <summary>Called at the top of OnGUI: notes mouse presses so the click check can see its own click.</summary>
        internal static void ObserveGuiEvent()
        {
            Event e = Event.current;
            if (s_step != Step.Idle && e != null && e.type == EventType.MouseDown && e.button == 0 && Time.unscaledTime >= s_listenFrom)
            {
                s_sawClick = true;
                s_clickAt = e.mousePosition; // GUI.matrix is still identity here: screen pixels
            }
        }

        private static void Start(bool inGame)
        {
            s_lines.Clear();
            s_pass = s_fail = s_skip = 0;
            s_restoreSeat = false;
            SharedControlPlugin.Log.LogInfo("Self-test: started (game Assembly-CSharp " + Compatibility.AssemblyHash + ").");
            Report("PASS", "game build has everything the mod calls" +
                           (Compatibility.SameBuildAsReference ? " (same build the mod was compiled against)" : " (different build than the mod was compiled against)"));

            if (!inGame)
            {
                Report("SKIP", "selection rule, pointer and click checks: load a save first");
                Finish();
                return;
            }
            if (GameState.InCombat || Cutscene.CutsceneActive ||
                (TacticalModeManager.IsTacticalModeEnabled && TacticalModeManager.IsInTacticalCombat()))
            {
                Report("SKIP", "selection rule, pointer and click checks: run this outside combat and cutscenes");
                Finish();
                return;
            }

            try
            {
                TestSelectionRule();
            }
            catch (Exception e)
            {
                Report("FAIL", "selection rule check crashed: " + e.GetType().Name + ": " + e.Message);
            }

            if (!RemotePointers.Active)
            {
                Report("SKIP", "pointer and click checks: tick \"Accept guests\" first");
                Finish();
                return;
            }
            s_seat = RemotePointers.FreeGuestSeat();
            if (s_seat == 0)
            {
                Report("SKIP", "pointer and click checks: every guest seat is in use (run it before guests join)");
                Finish();
                return;
            }
            try
            {
                s_link = new PointerLink("127.0.0.1", RemotePointers.Port.Value, RemotePointers.SessionCode.Value.Trim(), s_seat);
            }
            catch (Exception e)
            {
                Report("FAIL", "could not open a local test connection: " + e.Message);
                Finish();
                return;
            }
            s_step = Step.Pointer;
            s_stepStarted = Time.unscaledTime;
        }

        // ------------------------------------------------------------------
        //  1. Selection rule
        // ------------------------------------------------------------------
        private static void TestSelectionRule()
        {
            PartyManager manager = SingletonBehavior<PartyManager>.Instance;
            if (manager == null)
            {
                Report("SKIP", "selection rule: no party");
                return;
            }
            PartyMember a = null, b = null;
            List<PartyMember> primaries = manager.GetActivePrimaryPartyMembers();
            for (int i = 0; i < primaries.Count; i++)
            {
                PartyMember m = primaries[i];
                if (m == null || !m.IsControllable)
                {
                    continue;
                }
                if (a == null)
                {
                    a = m;
                }
                else if (SharedControlPlugin.NameOf(m) != SharedControlPlugin.NameOf(a))
                {
                    b = m;
                    break;
                }
            }
            if (a == null || b == null)
            {
                Report("SKIP", "selection rule: needs two controllable party members with different names");
                return;
            }
            if (!SharedControlPlugin.EnforceOutsideCombat.Value || !SharedControlPlugin.SelectOwnOnSwitch.Value)
            {
                Report("SKIP", "selection rule: this check needs EnforceOutsideCombat and SelectOwnOnSwitch switched on (their defaults)");
                return;
            }

            int savedSeat = SharedControlPlugin.ActiveSeat;
            List<PartyMember> savedSelection = new List<PartyMember>(manager.GetSelectedPartyMembers());
            Dictionary<string, int> test = new Dictionary<string, int>();
            test[SharedControlPlugin.NameOf(a)] = 1;
            test[SharedControlPlugin.NameOf(b)] = 2;
            Dictionary<string, int> savedAssignments = SharedControlPlugin.SwapAssignmentsForTest(test);
            try
            {
                // player 1 has control
                SharedControlPlugin.ActiveSeat = 1;
                manager.DeselectPartyMember(b);
                manager.SelectPartyMember(b);
                bool blocked = !manager.IsSelectedPartyMember(b);
                manager.SelectPartyMember(a);
                bool allowed = manager.IsSelectedPartyMember(a);
                Report(blocked && allowed ? "PASS" : "FAIL", "player 1 can select their own character" + (allowed ? "" : " [could NOT]") +
                                                              " and not player 2's" + (blocked ? "" : " [COULD]"));

                // hand over with the mod's own switch
                SharedControlPlugin.SetSeat(2, false);
                bool swapped = manager.IsSelectedPartyMember(b) && !manager.IsSelectedPartyMember(a);
                Report(swapped ? "PASS" : "FAIL", "handing control to player 2 selects their character and drops player 1's");

                manager.SelectPartyMember(a);
                bool blocked2 = !manager.IsSelectedPartyMember(a);
                Report(blocked2 ? "PASS" : "FAIL", "player 2 cannot select player 1's character");

                SharedControlPlugin.SetSeat(1, false);
                bool back = manager.IsSelectedPartyMember(a) && !manager.IsSelectedPartyMember(b);
                Report(back ? "PASS" : "FAIL", "control back to player 1 restores player 1's selection");

                SharedControlPlugin.SetSeat(0, false);
                manager.SelectPartyMember(a);
                manager.SelectPartyMember(b);
                bool free = manager.IsSelectedPartyMember(a) && manager.IsSelectedPartyMember(b);
                Report(free ? "PASS" : "FAIL", "\"Everyone\" mode lets both be selected together");
            }
            finally
            {
                // put everything back exactly as it was
                SharedControlPlugin.SwapAssignmentsForTest(savedAssignments);
                SharedControlPlugin.ForgetSelections();
                SharedControlPlugin.ActiveSeat = 0;
                List<PartyMember> now = new List<PartyMember>(manager.GetSelectedPartyMembers());
                for (int i = 0; i < now.Count; i++)
                {
                    if (!savedSelection.Contains(now[i]))
                    {
                        manager.DeselectPartyMember(now[i]);
                    }
                }
                for (int i = 0; i < savedSelection.Count; i++)
                {
                    if (savedSelection[i] != null)
                    {
                        manager.SelectPartyMember(savedSelection[i]);
                    }
                }
                SharedControlPlugin.ActiveSeat = savedSeat;
            }
        }

        // ------------------------------------------------------------------
        //  2 + 3. Simulated guest on this PC
        // ------------------------------------------------------------------
        internal static void Tick(bool inGame)
        {
            if (s_step == Step.Idle)
            {
                return;
            }
            try
            {
                float elapsed = Time.unscaledTime - s_stepStarted;
                float nx = s_haveTarget ? s_target.x / Screen.width : 0.5f;
                float ny = s_haveTarget ? s_target.y / Screen.height : 0.5f;

                switch (s_step)
                {
                    case Step.Pointer:
                    {
                        s_link.Update(true, nx, ny, 0, null);
                        float x, y;
                        bool visible;
                        if (RemotePointers.TryGetPointer(s_seat, out x, out y, out visible) && visible)
                        {
                            Report("PASS", "a guest's pointer reaches the game (simulated guest as " + SharedControlPlugin.SeatLabel(s_seat) +
                                           ", ping " + (s_link.PingMs >= 0 ? s_link.PingMs + " ms" : "not measured yet") + ")");
                            if (!s_haveTarget)
                            {
                                Report("SKIP", "click check: the panel must stay open during the test");
                                s_step = Step.Finish;
                                break;
                            }
                            // "Everyone" mode for a moment so the click is replayed plainly,
                            // without the take-control rules getting involved.
                            s_savedSeat = SharedControlPlugin.ActiveSeat;
                            s_restoreSeat = true;
                            SharedControlPlugin.ActiveSeat = 0;
                            s_mouseBefore = Input.mousePosition;
                            s_step = Step.ClickWait;
                            s_stepStarted = Time.unscaledTime;
                        }
                        else if (elapsed > 2.5f)
                        {
                            Report("FAIL", "a simulated guest on this PC got no pointer through (listener problem; see the log)");
                            s_step = Step.Finish;
                        }
                        break;
                    }

                    case Step.ClickWait: // let the host's own click on the button finish first
                    {
                        s_link.Update(true, nx, ny, 0, null);
                        if (elapsed > 0.6f)
                        {
                            s_mouseBefore = Input.mousePosition;
                            s_sawClick = false;
                            s_listenFrom = Time.unscaledTime;
                            s_step = Step.ClickSend;
                            s_stepStarted = Time.unscaledTime;
                        }
                        break;
                    }

                    case Step.ClickSend:
                    {
                        s_link.Update(true, nx, ny, elapsed < 0.12f ? 1 : 0, null);
                        if (elapsed > 0.2f)
                        {
                            s_step = Step.ClickObserve;
                            s_stepStarted = Time.unscaledTime;
                        }
                        break;
                    }

                    case Step.ClickObserve:
                    {
                        s_link.Update(true, nx, ny, 0, null);
                        if (elapsed < 1.5f || RemotePointers.Busy)
                        {
                            if (elapsed > 6f)
                            {
                                Report("FAIL", "the click replay did not finish within 6 s");
                                s_step = Step.Finish;
                            }
                            break;
                        }
                        if (!s_sawClick)
                        {
                            Report("FAIL", "replayed click never arrived in the game (last result: " + RemotePointers.LastOutcome(s_seat) + ")");
                        }
                        else
                        {
                            float off = Vector2.Distance(s_clickAt, s_target);
                            float tolerance = 4f * Mathf.Max(1f, Screen.height / 1080f);
                            Report(off <= tolerance ? "PASS" : "FAIL", "replayed click landed " + off.ToString("0.0") + " px from where the guest pointed" +
                                   (off <= tolerance ? "" : " (expected within " + tolerance.ToString("0") + " px; display scaling is the usual cause)"));
                        }
                        Vector2 mouseAfter = Input.mousePosition;
                        float moved = Vector2.Distance(mouseAfter, s_mouseBefore);
                        if (RemotePointers.RestoreHostCursor.Value)
                        {
                            Report(moved <= 4f ? "PASS" : "FAIL", "host's cursor was handed back to where it was (moved " + moved.ToString("0") +
                                   " px" + (moved <= 4f ? "" : "; did you move the mouse during the test?") + ")");
                        }
                        s_step = Step.Finish;
                        break;
                    }

                    case Step.Finish:
                        Finish();
                        break;
                }
            }
            catch (Exception e)
            {
                Report("FAIL", "self-test crashed: " + e.GetType().Name + ": " + e.Message);
                Finish();
            }
        }

        private static void Finish()
        {
            if (s_link != null)
            {
                try
                {
                    s_link.Update(false, 0f, 0f, 0, null); // leave politely: releases anything held
                    s_link.Dispose();
                }
                catch (Exception)
                {
                }
                s_link = null;
            }
            if (s_restoreSeat)
            {
                SharedControlPlugin.ActiveSeat = s_savedSeat;
                s_restoreSeat = false;
            }
            s_listenFrom = float.MaxValue;
            s_step = Step.Idle;
            string summary = "Result: " + s_pass + " passed, " + s_fail + " failed, " + s_skip + " skipped.";
            s_lines.Add(summary);
            SharedControlPlugin.Log.LogInfo("Self-test: " + summary);
        }

        /// <summary>Panel block. <paramref name="panel"/> and <paramref name="scale"/> locate the click target on screen.</summary>
        internal static void DrawPanelSection(Rect panel, float scale, bool inGame)
        {
            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            GUI.enabled = !Running;
            if (GUILayout.Button(Running ? "Testing - hands off the mouse ..." : "Run self-test", GUILayout.Width(250f)))
            {
                Start(inGame);
            }
            GUI.enabled = true;
            GUILayout.Box("click test target", GUILayout.Width(150f));
            if (Event.current.type == EventType.Repaint)
            {
                Rect box = GUILayoutUtility.GetLastRect();
                s_target = new Vector2((panel.x + box.center.x) * scale, (panel.y + box.center.y) * scale);
                s_haveTarget = true;
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            if (s_lines.Count == 0)
            {
                GUILayout.Label("Checks the mod inside your game in about five seconds. Run it outside combat; results also go to the log.");
            }
            for (int i = 0; i < s_lines.Count; i++)
            {
                GUILayout.Label(s_lines[i]);
            }
        }

        internal static void PanelClosed()
        {
            s_haveTarget = false;
        }
    }
}
