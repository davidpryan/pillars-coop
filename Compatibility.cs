// Checks, by name, that this build of the game still has everything the mod calls,
// before anything is patched. A different game build then produces one clear line in
// the log and an inert mod, instead of errors in the middle of play.
//
// Also records the game's identity (engine version, hash of the game code) in the
// log so a bug report says exactly which build it came from.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace SharedControl
{
    internal static class Compatibility
    {
        // SHA-256 of the Assembly-CSharp.dll this version was compiled against.
        internal const string ReferenceAssemblyHash = "70c1d7020947973cf7199bbbae5aa732643193f2b1b8f49b97ba5102950210c3";

        internal static bool Ok = true;
        internal static string Problem = "";
        internal static string AssemblyHash = "unknown";
        internal static bool SameBuildAsReference;

        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        internal static void Fail(string problem)
        {
            Ok = false;
            Problem = problem;
        }

        private static Type Find(Assembly game, string name, List<string> missing)
        {
            Type type = game.GetType(name, false);
            if (type == null)
            {
                missing.Add(name);
            }
            return type;
        }

        private static void Method(Type type, string name, List<string> missing, params Type[] args)
        {
            if (type == null)
            {
                return;
            }
            foreach (Type arg in args)
            {
                if (arg == null)
                {
                    return; // already reported as a missing type
                }
            }
            if (type.GetMethod(name, Any, null, args, null) == null)
            {
                missing.Add(type.Name + "." + name + "()");
            }
        }

        private static void Property(Type type, string name, List<string> missing)
        {
            if (type != null && type.GetProperty(name, Any) == null)
            {
                missing.Add(type.Name + "." + name);
            }
        }

        private static void Field(Type type, string name, List<string> missing)
        {
            if (type != null && type.GetField(name, Any) == null)
            {
                missing.Add(type.Name + "." + name);
            }
        }

        internal static void Check()
        {
            try
            {
                Assembly game = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.GetName().Name == "Assembly-CSharp")
                    {
                        game = assembly;
                        break;
                    }
                }
                if (game == null)
                {
                    Fail("the game's code (Assembly-CSharp) is not loaded");
                    return;
                }

                LogIdentity(game);

                List<string> missing = new List<string>();
                Type manager = Find(game, "Game.PartyManager", missing);
                Type member = Find(game, "Game.PartyMember", missing);
                Type data = Find(game, "Game.PartyMemberData", missing);
                Type names = Find(game, "Game.CharacterStatsUtility", missing);
                Type state = Find(game, "Game.GameState", missing);
                Type tactical = Find(game, "Game.TacticalModeManager", missing);
                Type cutscene = Find(game, "Game.Cutscene", missing);
                Type ui = Find(game, "Game.UI.InGameUIManager", missing);
                Type summon = Find(game, "Game.SummonedCharacter", missing);
                Type saved = Find(game, "Onyx.SavedGameObject", missing);
                Type singleton = Find(game, "Onyx.SingletonBehavior`1", missing);
                Find(game, "Game.AIController", missing);

                Method(manager, "SelectPartyMember", missing, member);
                Method(manager, "DeselectPartyMember", missing, member);
                Method(manager, "IsSelectedPartyMember", missing, member);
                Method(manager, "IsActivePartyMember", missing, member);
                Method(manager, "GetSelectedPartyMembers", missing);
                Method(manager, "GetActivePrimaryPartyMembers", missing);
                Method(manager, "EnsurePartyMemberSelected", missing);
                Method(manager, "SelectAllPartyMembers", missing);
                Method(manager, "IsPartyMemberSelected", missing);
                Method(member, "IsPrimaryPartyMember", missing);
                Property(member, "IsControllable", missing);
                Field(member, "PartyMemberData", missing);
                Property(data, "MasterReferenceGuid", missing);
                Property(data, "PartyMemberReferenceGuid", missing);
                Method(names, "Name", missing, typeof(GameObject));
                Property(state, "IsLoading", missing);
                Property(state, "InCombat", missing);
                Property(state, "IsInGameSession", missing);
                Property(tactical, "IsTacticalModeEnabled", missing);
                Method(tactical, "IsInTacticalCombat", missing);
                Property(tactical, "WhoseTurn", missing);
                Property(cutscene, "CutsceneActive", missing);
                Property(ui, "MouseOverUI", missing);
                Property(summon, "Summoner", missing);
                Property(saved, "GameObject", missing);
                Property(singleton, "Instance", missing);

                if (missing.Count > 0)
                {
                    Fail("this game build lacks " + missing.Count + " thing(s) the mod needs: " + string.Join(", ", missing.ToArray()));
                }
            }
            catch (Exception e)
            {
                Fail("the compatibility check itself failed (" + e.GetType().Name + ": " + e.Message + ")");
            }
        }

        private static void LogIdentity(Assembly game)
        {
            try
            {
                string path = game.Location;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    using (SHA256 sha = new SHA256Managed())
                    using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        byte[] hash = sha.ComputeHash(stream);
                        StringBuilder sb = new StringBuilder(64);
                        for (int i = 0; i < hash.Length; i++)
                        {
                            sb.Append(hash[i].ToString("x2"));
                        }
                        AssemblyHash = sb.ToString();
                    }
                }
                SameBuildAsReference = AssemblyHash == ReferenceAssemblyHash;
                SharedControlPlugin.Log.LogInfo("Game identity: Unity " + Application.unityVersion + ", game version " + Application.version +
                    ", Assembly-CSharp SHA-256 " + AssemblyHash +
                    (SameBuildAsReference ? " (the build this mod was compiled against)"
                                          : " (not the build this mod was compiled against; the checks below decide whether it can run)"));
            }
            catch (Exception e)
            {
                SharedControlPlugin.Log.LogWarning("Could not read the game's identity: " + e.Message);
            }
        }
    }
}
