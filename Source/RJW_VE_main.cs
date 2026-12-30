using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using rjw;
using UnityEngine;
using VanillaRacesExpandedHighmate;
using Verse;

namespace RJW_VE_patches
{
	/// <summary>
	/// "Slow mirror": Highmate's lovin' need (renamed psychic intimacy) keeps its own ~30-day clock, but RJW sets
	/// how fast it runs (sex drive) and how much each act refills it (the sex need gain of that act).
	/// Equations VE-01 / VE-02 in the equations workbook.
	/// </summary>
	[StaticConstructorOnStartup]
	public static class RJW_VE_main
	{
		static RJW_VE_main()
		{
			var harmony = new Harmony("com.rjw.ve_highmate_patch");
			harmony.PatchAll(typeof(RJW_VE_main).Assembly);
			// After every static constructor, so the other mods' patches exist when we remove them.
			LongEventHandler.ExecuteWhenFinished(() =>
			{
				OtherRefills.Remove(harmony);
				OtherMods.Patch(harmony);
			});
			PsychicIntimacyText.Apply();
			if (Prefs.DevMode)
				IntimacyMath.SelfCheck();
		}
	}

	/// <summary>VE-01: decay. Highmate's flat 1/30 per day becomes (1/30) x m per day.</summary>
	public static class IntimacyMath
	{
		public const float HighmateDecayPerInterval = 8.33E-05f; // Highmate: 1/30 per day, 400 intervals a day
		public const float MinFactor = 0.5f, MaxFactor = 2f;

		/// <summary>m = clamp(sqrt(RJW sex drive x RJW sex-need fall factor), 0.5, 2): 15 to 60 days, 30 at drive 1.</summary>
		public static float DecayFactor(float sexDrive, float fallFactor)
			=> Mathf.Clamp(Mathf.Sqrt(Mathf.Max(0f, sexDrive * fallFactor)), MinFactor, MaxFactor);

		/// <summary>Dev mode only: the decay factor gives the days in VE-01.</summary>
		internal static void SelfCheck()
		{
			(float drive, float fall, float m)[] cases =
			{
				(1f, 1f, 1f), (4f, 1f, 2f), (9f, 1f, 2f), (0.25f, 1f, 0.5f), (0f, 1f, 0.5f), (1f, 2f, 1.4142f), (3f, 1f, 1.7321f),
			};
			foreach (var c in cases)
				if (Mathf.Abs(DecayFactor(c.drive, c.fall) - c.m) > 0.001f)
					Log.Error($"[RJW VE patches] self-check failed: DecayFactor({c.drive}, {c.fall}) = {DecayFactor(c.drive, c.fall)}, expected {c.m}");
		}

		/// <summary>RJW holds the sex need of asexual pawns and pawns who can't have sex: they keep Highmate's own clock.</summary>
		public static bool RjwDrivesNeed(Pawn pawn)
			=> pawn.needs?.TryGetNeed<Need_Sex>() != null && !xxx.is_asexual(pawn) && xxx.can_do_loving(pawn);
	}

	[HarmonyPatch(typeof(Need_Lovin), nameof(Need_Lovin.NeedInterval))]
	public static class Need_Lovin_NeedInterval_Patch
	{
		public static bool Prefix(Need_Lovin __instance, Pawn ___pawn)
		{
			if (___pawn == null || !IntimacyMath.RjwDrivesNeed(___pawn))
				return true; // Highmate's own decay
			if (__instance.IsFrozen)
				return false;
			float m = IntimacyMath.DecayFactor(xxx.get_sex_drive(___pawn), Need_Sex.GetFallFactorFor(___pawn));
			__instance.CurLevel -= IntimacyMath.HighmateDecayPerInterval * m;
			if (__instance.CurLevel < 0.01f)
				__instance.TriggerBreak(); // gives up and leaves; see Need_Lovin_TriggerBreak_Patch
			return false;
		}
	}

	/// <summary>
	/// Highmate resets the need to 50% even if nobody left: slaves and prisoners can't take this break, nor can anyone asleep or downed.
	/// Now it stays empty and tries again, and is only reset once they really leave.
	/// </summary>
	[HarmonyPatch(typeof(Need_Lovin), nameof(Need_Lovin.TriggerBreak))]
	public static class Need_Lovin_TriggerBreak_Patch
	{
		public static bool Prefix(Need_Lovin __instance, Pawn ___pawn)
		{
			if (InternalDefOf.GiveUpExit.Worker.TryStart(___pawn, "VRE_NotEnoughLovin".Translate(), true))
				__instance.CurLevel = 0.5f;
			return false;
		}
	}

	/// <summary>For other mods (RJW Firm Hand calls this by name): refill outside of an RJW act.</summary>
	public static class PsychicIntimacy
	{
		public static void Refill(Pawn pawn, float amount)
		{
			if (amount > 0f && pawn?.needs?.TryGetNeed<Need_Lovin>() is Need_Lovin lovin)
				lovin.CurLevel += amount;
		}
	}

	/// <summary>
	/// VE-02: refill. Lovin' += what RJW (and every other mod) tried to add to the sex need during SatisfyPersonal,
	/// measured before the need's cap at 100%, floored at 0. A rape victim or a denied pawn gets nothing.
	/// VE-03: x1.5 with the partner they are psychically bonded to.
	/// </summary>
	[HarmonyPatch(typeof(SexUtility), nameof(SexUtility.SatisfyPersonal))]
	public static class SatisfyPersonal_Patch
	{
		[ThreadStatic] internal static Pawn capturing;
		[ThreadStatic] internal static float added;
		[ThreadStatic] private static float factor;
		[ThreadStatic] private static int depth;

		[HarmonyPriority(Priority.First)]
		public static void Prefix(SexProps props)
		{
			if (depth++ > 0)
				return;
			capturing = IsRapeVictim(props) || OtherMods.Denied(props?.pawn) ? null : props?.pawn; // null: neither hook adds anything, and no dev warning
			added = 0f;
			factor = Bonded(props?.pawn, props?.partner) ? BondFactor : 1f;
		}

		[HarmonyPriority(Priority.Last)]
		public static void Finalizer()
		{
			if (--depth > 0)
				return;
			Pawn pawn = capturing;
			float gain = added;
			capturing = null;
			added = 0f;
			Need_Lovin lovin = pawn?.needs?.TryGetNeed<Need_Lovin>();
			if (lovin == null)
				return;
			if (gain > 0f)
				lovin.CurLevel += gain * factor;
			else if (Prefs.DevMode && !warnedNoGain && pawn.needs.TryGetNeed<Need_Sex>() != null)
			{
				// An RJW update that stops setting Need_Sex.CurLevel here would silently starve Highmates.
				warnedNoGain = true;
				Log.Warning($"[RJW VE patches] RJW sex gave {pawn.LabelShort} no sex need gain, so psychic intimacy was not refilled. If this happens after every act, RJW changed how SatisfyPersonal sets the need.");
			}
		}

		private static bool warnedNoGain;

		public const float BondFactor = 1.5f;

		internal static bool Bonded(Pawn pawn, Pawn partner)
			=> partner != null && pawn?.health?.hediffSet?.hediffs.Any(h => h is Hediff_PsychicBond bond && bond.target == partner) == true;

		/// <summary>The receiver of a rape (or a bound pawn without a partner). Not isRapist: RJW copies that flag to both sides.</summary>
		internal static bool IsRapeVictim(SexProps props)
			=> props != null && props.isRape && (props.isReceiver || props.partner == null);
	}

	[HarmonyPatch(typeof(Need_Sex), nameof(Need_Sex.CurLevel), MethodType.Setter)]
	public static class Need_Sex_CurLevel_Patch
	{
		public static void Prefix(Need_Sex __instance, Pawn ___pawn, float value)
		{
			if (SatisfyPersonal_Patch.capturing != null && ___pawn == SatisfyPersonal_Patch.capturing)
				SatisfyPersonal_Patch.added += value - __instance.CurLevel; // uncapped request
			else if (OtherMods.roadShow)
				PsychicIntimacy.Refill(___pawn, OtherMods.RoadShowRefill);
		}
	}

	/// <summary>This patch replaces the other mods that set lovin' to 100% after any RJW sex.</summary>
	internal static class OtherRefills
	{
		private static readonly (string owner, string patchType, string target)[] Known =
		{
			("com.RJWHighmatePatch", "RJW_LovinSex_Patch", "rjw.SexUtility:SatisfyPersonal"), // Kilana's VRE Highmates and RJW Compatibility Patch
			("ReSpliceCharmweavers.Mod", "VRE_Highmate_RJW_patch", "rjw.AfterSexUtility:FinalizeThought"), // ReSplice: Charmweavers
		};

		internal static void Remove(Harmony harmony)
		{
			foreach (var (owner, patchType, target) in Known)
			{
				var method = AccessTools.Method(target);
				var info = method == null ? null : Harmony.GetPatchInfo(method);
				if (info == null)
					continue;
				foreach (Patch p in info.Postfixes.Where(p => p.owner == owner && p.PatchMethod.DeclaringType?.Name == patchType).ToList())
				{
					harmony.Unpatch(method, p.PatchMethod);
					Log.Message($"[RJW VE patches] Psychic intimacy replaces {patchType} ({owner}).");
				}
			}
		}
	}

	/// <summary>Optional mods, found by name. A warning if one is on but its method is gone.</summary>
	internal static class OtherMods
	{
		/// <summary>VE-04: what Hotels and Recreation adds to the sex need per road show client. It caps the need itself, so the real amount can't be measured.</summary>
		public const float RoadShowRefill = 0.2f;

		internal static bool roadShow;
		private static Func<Pawn, bool> isDenied;

		/// <summary>RJW Dynamics puts the sex need of a denied pawn back after the act.</summary>
		internal static bool Denied(Pawn pawn) => pawn != null && isDenied != null && isDenied(pawn);

		internal static void Patch(Harmony harmony)
		{
			// Sets the need to 100% after any act between two people. Its caller also does the blood feeding, so only this step is skipped.
			if (Find("vegapnk.rjw.genes", "RJWLoveFeeding.LustFeeding:FillNeed") is MethodInfo fill)
			{
				harmony.Patch(fill, prefix: new HarmonyMethod(typeof(OtherMods), nameof(Skip)));
				Log.Message("[RJW VE patches] Psychic intimacy replaces LustFeeding.FillNeed (RJW Genes).");
			}
			if (Find("probablyinert.rjwdynamics", "RJWDynamics.Denial:IsDenied") is MethodInfo denied)
				isDenied = (Func<Pawn, bool>)Delegate.CreateDelegate(typeof(Func<Pawn, bool>), denied);
			// Paid sex in a caravan, without an RJW act.
			if (Find("robtrg.hotelsandrecreation", "RJWHotel.RJWIntegration.WorldComponent_RoadShow:Hour") is MethodInfo hour)
				harmony.Patch(hour, prefix: new HarmonyMethod(typeof(OtherMods), nameof(RoadShowStart)), finalizer: new HarmonyMethod(typeof(OtherMods), nameof(RoadShowEnd)));
		}

		private static MethodInfo Find(string packageId, string method)
		{
			if (ModLister.GetActiveModWithIdentifier(packageId, true) == null)
				return null;
			MethodInfo found = AccessTools.Method(method);
			if (found == null)
				Log.Warning($"[RJW VE patches] {packageId} is on, but {method} was not found. Its link with psychic intimacy is off.");
			return found;
		}

		public static bool Skip() => false;
		public static void RoadShowStart() => roadShow = true;
		public static void RoadShowEnd() => roadShow = false;
	}

	/// <summary>English Keyed text for the renamed need (other languages keep theirs).</summary>
	internal static class PsychicIntimacyText
	{
		private static readonly Dictionary<string, string> Keyed = new Dictionary<string, string>
		{
			{ "VRE_NotEnoughLovin", "Went too long without psychic intimacy" },
			{ "VRE_LovinNeed", "Low psychic intimacy" },
			{ "VRE_LovinNeedDesc", "These people have low psychic intimacy (less than 50%). It drains over about a month, faster for those with a high sex drive. If it reaches 0%, they will attempt to leave the colony:\n\n{0}" },
		};

		internal static void Apply() => Apply(LanguageDatabase.defaultLanguage);

		internal static void Apply(LoadedLanguage lang)
		{
			if (lang?.folderName != LanguageDatabase.DefaultLangFolderName)
				return;
			foreach (var kv in Keyed)
				if (lang.keyedReplacements.TryGetValue(kv.Key, out var r))
					r.value = kv.Value;
		}
	}

	/// <summary>A language change reloads English keyed text without rerunning our static constructor: apply again.</summary>
	[HarmonyPatch(typeof(LoadedLanguage), nameof(LoadedLanguage.LoadData))]
	public static class LoadedLanguage_LoadData_Patch
	{
		public static void Postfix(LoadedLanguage __instance) => PsychicIntimacyText.Apply(__instance);
	}
}
