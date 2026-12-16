using HarmonyLib;
using rjw;
using VanillaRacesExpandedHighmate;
using Verse;

namespace RJW_VE_patches
{
	/// <summary>Keeps Highmate's Lovin' need equal to RJW's sex need, so RJW sex fulfils it.
	/// Rebuilt for 1.6/1.7 from the decompiled 1.5 DLL (igidim and nil); the old extra patch on
	/// Need_Lovin.NeedInterval did nothing (it only acted when the need was Need_Sex) and is dropped.</summary>
	[StaticConstructorOnStartup]
	public static class RJW_VE_main
	{
		static RJW_VE_main()
		{
			new Harmony("com.rjw.ve_highmate_patch").PatchAll(typeof(RJW_VE_main).Assembly);
		}
	}

	[HarmonyPatch(typeof(Need_Sex), nameof(Need_Sex.NeedInterval))]
	public static class Need_Sex_NeedInterval_Patch
	{
		public static void Postfix(Need_Sex __instance, Pawn ___pawn)
		{
			Need_Lovin lovin = ___pawn?.needs?.TryGetNeed<Need_Lovin>();
			if (lovin != null)
				lovin.CurLevel = __instance.CurLevel;
		}
	}
}
