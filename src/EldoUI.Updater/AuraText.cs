// The line under "Check Wago for updates to my auras": what the last check found, or what turning it on means.
// Shared by the Windows and the Linux window.
using EldoUI.Updater.Core;

namespace EldoUI.Updater
{
	static class AuraText
	{
		public static string Status(bool on, bool busy, AuraResult r)
		{
			if (!on) return T.S("auras.off");
			if (busy) return T.S("auras.checking");
			if (r == null) return T.S("auras.waiting");
			switch (r.Outcome)
			{
				case AuraOutcome.NoAddon: return T.S("auras.noaddon");
				case AuraOutcome.NoAuras: return T.S("auras.none");
				case AuraOutcome.Checked: return r.Updates > 0 ? T.F("auras.ready", r.Updates) : T.F("auras.current", r.Auras);
				case AuraOutcome.RateLimited: return T.S("auras.ratelimited");
				case AuraOutcome.Offline:
				case AuraOutcome.Failed: return T.S("auras.failed");
				default: return T.S("auras.waiting");
			}
		}
	}
}
