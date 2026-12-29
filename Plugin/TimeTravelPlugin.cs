using System;
using System.Reflection;
using BepInEx;
using BepInEx.Unity.Mono;
using BepInEx.Unity.Mono.Configuration;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace TimeTravelMod
{
	[BepInPlugin("JuanBerta.Obenseuer.TimeTravel", "Time Travel", "1.6.1")]
	public class TimeTravelPlugin : BaseUnityPlugin
	{
		internal static ConfigEntry<KeyboardShortcut> StartTravelKey;
		internal static ConfigEntry<bool> CanBeArrested;
		internal static ConfigEntry<bool> RequireTiredness;
		internal static ConfigEntry<bool> ShowerWhileSleeping;

		// True only while the mod-driven custom waiting session is running
		// (between the StartSleep invocation and the vanilla wake-up that clears
		// waitingType). The Harmony patches use this to decide when to suppress
		// the natural wake-up and to re-allow cancelling.
		internal static bool TravelActive;
		internal static float travelStartTime;

		// Set when F10 opens the vanilla sleep-selection UI with the tiredness
		// bypass enabled. Consumed by SleepBypassPatch on the first Sleep() call
		// that happens while that UI is actually visible, so beds / alarm clocks
		// used outside a mod-opened session keep the vanilla tiredness gate.
		internal static bool UiSleepArmed;

		// Keyboard selection in the wake-up time picker: W/S choose hours or minutes, A/D change it (hold to repeat).
		internal static bool EditMinutes;
		internal static ConfigEntry<int> MinuteStep;
		internal static ConfigEntry<bool> RecoverAddictions;
		internal static ConfigEntry<bool> SleepNeverTires;
		internal static ConfigEntry<int> CraftRadius;
		// Line under the wake-up time after pressing C (what was found, or why nothing was).
		internal static string CraftNote = "";
		private static float holdNext;
		private static int holdDir;

		// Static alias so nested patch classes can log (BaseUnityPlugin.Logger is protected).
		internal static ManualLogSource ModLogger;

		private void Awake()
		{
			StartTravelKey = Config.Bind("General", "StartTravelKey", new KeyboardShortcut(KeyCode.F10), "Open the vanilla sleep-time selection UI (like the alarm clock) to choose the hour you want to wake up at.");
			CanBeArrested = Config.Bind("General", "CanBeArrested", true, "Whether skipping time can trigger the vanilla arrest check like a normal sleep.");
			RequireTiredness = Config.Bind("General", "RequireTiredness", false, "If true, time travel only works when the player is tired enough to sleep (vanilla restriction).");

			MinuteStep = Config.Bind("Selection", "MinuteStep", 5, new ConfigDescription("Minutes added or removed by one A/D press while the minutes are selected.", new AcceptableValueRange<int>(1, 30)));
			CraftRadius = Config.Bind("Selection", "CraftRadius", 25, new ConfigDescription("With C in the wake-up picker, only crafting stations this close to you (in metres) are counted.", new AcceptableValueRange<int>(3, 200)));
			ShowerWhileSleeping = Config.Bind("General", "ShowerWhileSleeping", true, "If you sleep with Time Travel while standing under a running shower, you get the cleanliness it would give for the whole time you sleep (the game only counts one second at a time, so skipped time gave nothing).");

			RecoverAddictions = Config.Bind("General", "RecoverAddictionsWhileSleeping", true, "Addictions wear off while you sleep (Time Travel or a bed) as fast as they do while you are awake. Cravings still do not build up while sleeping.");

			SleepNeverTires = Config.Bind("General", "SleepNeverLowersRest", true, "The game keeps a hidden sleep debt (from coffee, energy items and staying up past zero tiredness) and adds it to your tiredness in big steps when you sleep, so even a short sleep could leave you exhausted. With this on, sleeping pays the debt off without ever lowering your rest: it just stays level until the debt is gone. Applies to Time Travel and beds.");

			Harmony harmony = new Harmony("JuanBerta.Obenseuer.TimeTravel");
			harmony.PatchAll();
			MethodInfo pauseKey = AccessTools.Method(typeof(InputManager), "GetKeyDown", new[] { typeof(string) });
			if (pauseKey != null) harmony.Patch(pauseKey, postfix: new HarmonyMethod(typeof(TimeTravelPlugin), nameof(PauseKeyGuard)));
			ModLogger = Logger;
			Logger.LogInfo("Time Travel loaded (wake-up-hour sleep selection, ESC to cancel; tiredness bypass " + (RequireTiredness.Value ? "disabled" : "enabled") + ").");
		}

		private void Update()
		{
			if (StartTravelKey.Value.IsDown())
			{
				OpenSleepSelection();
			}

			PickerKeys();

			// Session housekeeping for the custom waiting path.
			if (TravelActive)
			{
				WaitingController wc = WaitingController.instance;
				if (wc == null)
				{
					TravelActive = false;
					return;
				}

				// Normal finish: the alarm / cancel / event cleared waitingType.
				if (wc.waitingType == WaitingController.Type.None)
				{
					TravelActive = false;
					Logger.LogInfo("Time Travel: session finished, guard disarmed.");
					return;
				}

				// Fallback finish: alarm already expired but CheckEvent could not
				// wake the player (e.g. an event locked waitingType). Retry the
				// vanilla wake-up - WakeupInterceptPatch lets it through because
				// currentSleepSetTime <= 0.
				int remaining = Traverse.Create(wc).Field("currentSleepSetTime").GetValue<int>();
				if (remaining <= 0)
				{
					wc.Wakeup(true);
				}
			}
		}

		private static void PickerKeys()
		{
			WaitingUI ui = WaitingUI.instance;
			if (!UiSleepArmed || ui == null || !ui.waitingUIisVisible)
			{
				UiSleepArmed = false; CraftNote = ""; holdDir = 0;
				return;
			}
			if (Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.S) || Input.GetKeyDown(KeyCode.UpArrow) || Input.GetKeyDown(KeyCode.DownArrow))
			{
				EditMinutes = !EditMinutes; CraftNote = ""; Refresh(ui);
			}
			if (Input.GetKeyDown(KeyCode.C)) UntilCraftsDone(ui);
			int dir = (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) ? 1 : (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) ? -1 : 0;
			if (dir == 0) { holdDir = 0; return; }
			float now = Time.unscaledTime;
			if (dir != holdDir) { holdDir = dir; holdNext = now + 0.35f; Step(ui, dir); }
			else if (now >= holdNext) { holdNext = now + 0.07f; Step(ui, dir); }
		}

		private static void Step(WaitingUI ui, int dir)
		{
			try
			{
				var slider = Traverse.Create(ui).Field("setAlarmSlider").GetValue<UnityEngine.UI.Slider>();
				if (slider == null) return;
				CraftNote = ""; // the time is being changed by hand
				float dur = slider.value + dir * (EditMinutes ? MinuteStep.Value * 60f : 3600f);
				// wrap around the day: the picker always means "the next time the clock shows this"
				while (dur < 600f) dur += 86400f;
				while (dur > 86400f) dur -= 86400f;
				if (dur < 600f) dur = 600f;
				ui.ChangeSleepTimeAndSlider(dur);
			}
			catch (Exception e) { ModLogger.LogWarning("Time Travel: picker step failed: " + e.Message); }
		}

		/// <summary>
		/// C in the picker: wake up when the crafts running near the player are done. Only stations that work
		/// on their own count: the ones that need the player (RequirePlayer) pause when you leave them, so
		/// sleeping would not move them. Farming and animals are not crafting stations, so they never count.
		/// </summary>
		private static void UntilCraftsDone(WaitingUI ui)
		{
			try
			{
				GameObject player = GameObject.FindWithTag("Player");
				if (player == null) return;
				int stations = 0, longest = 0;
				foreach (manufacturing station in UnityEngine.Object.FindObjectsByType<manufacturing>(FindObjectsSortMode.None))
				{
					if (station.RequirePlayer || Vector3.Distance(station.transform.position, player.transform.position) > CraftRadius.Value) continue;
					var crafts = Traverse.Create(station).Field("craftsInProgresses").GetValue<System.Collections.Generic.List<CraftInProgress>>();
					if (crafts == null) continue;
					bool counted = false;
					foreach (CraftInProgress craft in crafts)
					{
						// a stopped timer (no power or fuel) would never finish
						if (craft == null || craft.timer == null || craft.timer.stopped || craft.timer.remainingInSeconds <= 0) continue;
						counted = true;
						longest = Math.Max(longest, craft.timer.remainingInSeconds);
					}
					if (counted) stations++;
				}

				if (stations == 0) CraftNote = "No crafts running nearby";
				else
				{
					// one extra minute so the last craft is really done; the slider goes from 10 minutes to 24 hours
					float duration = Mathf.Clamp(longest + 60f, 600f, 86400f);
					CraftNote = longest + 60 > 86400 ? "Crafts need more than a day" : "Crafts done: " + stations + (stations == 1 ? " station" : " stations");
					ui.ChangeSleepTimeAndSlider(duration);
				}
				Refresh(ui);
				ModLogger.LogInfo("Time Travel: until crafts finish: " + stations + " station(s), " + longest + " second(s) left.");
			}
			catch (Exception e) { ModLogger.LogWarning("Time Travel: could not read the crafting stations: " + e.Message); }
		}

		private static void Refresh(WaitingUI ui)
		{
			try { var slider = Traverse.Create(ui).Field("setAlarmSlider").GetValue<UnityEngine.UI.Slider>(); if (slider != null) ui.ChangeSleepTimeAndSlider(slider.value); } catch (Exception) { }
		}

		private static int swallowedFrame = -1;

		/// <summary>
		/// ESC (the game's pause key) cancels the sleep selection or the sleep instead of opening the pause menu.
		/// Every read of the key that frame gets the same answer, so the game's other checks can't pause it too.
		/// </summary>
		private static void PauseKeyGuard(string key, ref bool __result)
		{
			if (key != "Pause Menu" || !__result) return;
			WaitingUI ui = WaitingUI.instance;
			if (UiSleepArmed && ui != null && ui.waitingUIisVisible)
			{
				UiSleepArmed = false;
				ui.CloseTimeSetUI();
				ModLogger.LogInfo("Time Travel: sleep selection cancelled by ESC.");
				swallowedFrame = Time.frameCount;
			}
			else if (TravelActive && Time.unscaledTime - travelStartTime > 0.5f)
			{
				// Manual cancel: re-arms the vanilla wake-up path. If the vanilla cancel does not exist
				// for sleeping, the alarm clock still wakes the player on time.
				WaitingController wc = WaitingController.instance;
				if (wc != null)
				{
					wc.alarmEnabled = false;
					Traverse.Create(wc).Field("currentSleepSetTime").SetValue(0);
					wc.Wakeup(false);
				}
				TravelActive = false;
				ModLogger.LogInfo("Time Travel: sleep cancelled by ESC.");
				swallowedFrame = Time.frameCount;
			}
			else if (swallowedFrame != Time.frameCount) return;
			__result = false;
		}

		private void OpenSleepSelection()
		{
			WaitingController wc = WaitingController.instance;
			if (wc == null)
			{
				Logger.LogWarning("Time Travel: WaitingController not available.");
				return;
			}
			if (wc.waitingType != WaitingController.Type.None)
			{
				Logger.LogWarning("Time Travel: already waiting / sleeping / busy.");
				return;
			}
			if (!wc.CanStartWaitingStaus || WaitingController.WaitingBlocked)
			{
				Logger.LogWarning("Time Travel: waiting is blocked right now.");
				return;
			}
			if (RequireTiredness.Value && !PlayerStats.instance.tiredness.CheckTiredness())
			{
				Logger.LogWarning("Time Travel: player is not tired enough to sleep.");
				return;
			}

			// Mirror Sleep.Use() with hasAlarmClock=true: WaitingUI.SetTimeOpen
			// then shows the hour slider (setAlarm) and lets the player choose
			// how long to sleep, exactly like an alarm clock. ShowTimeSetUI
			// writes quality / canBeArrested / sleepingEvents / usePassoutEvents /
			// crimeArrest / hasAlarmClock, so the later StartSleep reuses them.
			UiSleepArmed = !RequireTiredness.Value;
			// reset before the picker draws its label, or the last opening's text shows again
			EditMinutes = false; holdDir = 0; CraftNote = "";
			wc.ShowTimeSetUI(0f, CanBeArrested.Value, null, false, 0.1f, null, true);

			WaitingUI ui = WaitingUI.instance;
			if (UiSleepArmed && ui != null)
			{
				// Make sure the whole day is reachable on the vanilla slider so the
				// player can pick any wake-up hour.
				Traverse.Create(ui).Field("setAlarmSlider").GetValue<UnityEngine.UI.Slider>().maxValue = 86400f;
				// Default: wake up 8 hours from now (fine-tune with the slider).
				ui.ChangeSleepTimeAndSlider(8f * 3600f);
			}
			Logger.LogInfo("Time Travel: sleep-time selection opened.");
		}
	}

	// The shower (SaunaCooling) adds cleanliness once per in-game second while the player stands in it. While a
	// Time Travel sleep skips hours, those seconds pass in big jumps, so almost nothing was added. Hygiene is
	// updated with the number of seconds that passed: while sleeping under a running shower we add what the
	// shower gives per minute for all of them. The water the shower uses is already counted by the game.
	[HarmonyPatch(typeof(PlayerStatsHygiene), "UpdateStats")]
	internal static class ShowerWhileSleepingPatch
	{
		private static SaunaCooling[] spots = new SaunaCooling[0];
		private static float nextScan;
		private static float checkedSession = -1f;
		private static SaunaCooling anchor;     // the shower the player was standing in when the sleep began
		private static bool logged;

		// While the player stands in a running shower, SaunaCooling.OnTriggerStay runs every physics step. Remember
		// the last one: it tells us which shower the player fell asleep in, with no guessing from positions.
		internal static SaunaCooling lastStay;
		internal static float lastStayTime = -100f;

		internal static void Postfix(PlayerStatsHygiene __instance, int sec)
		{
			try
			{
				if (!TimeTravelPlugin.ShowerWhileSleeping.Value || !TimeTravelPlugin.TravelActive) return;
				if (WaitingController.instance == null || !WaitingController.instance.IsSleeping || sec <= 0) return;

				if (checkedSession != TimeTravelPlugin.travelStartTime)
				{
					checkedSession = TimeTravelPlugin.travelStartTime;
					logged = false;
					anchor = (lastStay != null && Time.time - lastStayTime < 3f) ? lastStay : null;
				}

				SaunaCooling shower = null;
				if (anchor != null && anchor.On && anchor.enabled && anchor.gameObject.activeInHierarchy) shower = anchor;
				if (shower == null) shower = FindByPosition();
				if (shower == null)
				{
					if (!logged) { logged = true; TimeTravelPlugin.ModLogger.LogInfo("Shower while sleeping: no running shower found" + (anchor != null ? " (the one you were in is off or out of water)" : "") + "."); }
					return;
				}
				if (!logged) { logged = true; TimeTravelPlugin.ModLogger.LogInfo("Shower while sleeping: adding " + shower.ImproveHygienePerMinute + " cleanliness per minute."); }
				__instance.UpdateValues(shower.ImproveHygienePerMinute / 60f * sec);
			}
			catch (Exception e) { TimeTravelPlugin.ModLogger.LogWarning("Shower while sleeping: " + e.Message); }
		}

		// Fallback: a running shower whose trigger area contains the player.
		private static SaunaCooling FindByPosition()
		{
			if (Time.unscaledTime >= nextScan)
			{
				nextScan = Time.unscaledTime + 2f;
				spots = UnityEngine.Object.FindObjectsByType<SaunaCooling>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
			}
			GameObject player = GameObject.FindWithTag("Player");
			if (player == null) return null;
			Vector3 pos = player.transform.position;
			foreach (SaunaCooling s in spots)
			{
				if (s == null || !s.On || !s.enabled || !s.gameObject.activeInHierarchy) continue;
				foreach (Collider c in s.GetComponentsInChildren<Collider>())
				{
					if (c == null || !c.isTrigger || !c.enabled) continue;
					try { if ((c.ClosestPoint(pos) - pos).sqrMagnitude < 0.0025f) return s; } catch (Exception) { }
				}
			}
			return null;
		}
	}

	[HarmonyPatch(typeof(SaunaCooling), "OnTriggerStay")]
	internal static class ShowerStayPatch
	{
		internal static void Postfix(SaunaCooling __instance, Collider other)
		{
			if (__instance.On && other.CompareTag("Player"))
			{
				ShowerWhileSleepingPatch.lastStay = __instance;
				ShowerWhileSleepingPatch.lastStayTime = Time.time;   // game time: it stands still while the sleep menu is open
			}
		}
	}

	// Root cure for the natural wake-up: runs at the very start of
	// PlayerStatsTiredness.UpdateStats, i.e. before the sleeping branch decides
	// whether currentStatus dropped to 0. Clamping there removes the
	// frame-vs-tick race entirely (no coroutine involved).
	[HarmonyPatch(typeof(PlayerStatsTiredness), "UpdateStats")]
	internal static class TirednessNaturalWakePatch
	{
		internal static void Prefix(PlayerStatsTiredness __instance)
		{
			if (TimeTravelPlugin.TravelActive && WaitingController.instance != null && WaitingController.instance.IsSleeping && __instance.currentStatus <= 0f)
			{
				__instance.currentStatus = 1f;
			}
		}
	}

	// Safety net that also covers need-based and event wake-ups: every vanilla
	// Wakeup() call is blocked while the mod alarm is still counting down
	// (alarmEnabled && currentSleepSetTime > 0), no matter where it comes from
	// (natural wake-up branch, CheckEvent need check, SleepEventController, ...).
	// Alarm expiry (currentSleepSetTime <= 0) and sessions without the mod flag
	// always pass through.
	[HarmonyPatch(typeof(WaitingController), "Wakeup")]
	internal static class WakeupInterceptPatch
	{
		internal static bool Prefix(WaitingController __instance)
		{
			if (TimeTravelPlugin.TravelActive && __instance.alarmEnabled)
			{
				int remaining = Traverse.Create(__instance).Field("currentSleepSetTime").GetValue<int>();
				if (remaining > 0)
				{
					return false;
				}
			}
			return true;
		}
	}

	// Replaces the vanilla "Sleeping: X:XX" / duration counter with the actual
	// wake-up clock time while the mod session is active, so the sleep-selection
	// slider reads as "which hour will I wake up" instead of "how many hours
	// will I sleep". During the sleep it keeps showing the fixed target time
	// (remaining time ticks down while the game clock advances).
	[HarmonyPatch(typeof(WaitingUI), "UpdateSleptTime")]
	internal static class WakeUpTimeDisplayPatch
	{
		internal static bool Prefix(WaitingUI __instance, float sleepingTimeSeconds)
		{
			if (!TimeTravelPlugin.UiSleepArmed && !TimeTravelPlugin.TravelActive)
			{
				return true;
			}
			TimeOfDayAzure tod = TimeOfDayAzure.instance;
			if (tod == null)
			{
				return true;
			}
			float nowSeconds = tod.currentTimeAndDay.hours * 3600f + tod.currentTimeAndDay.minutes * 60f;
			float wakeSeconds = nowSeconds + sleepingTimeSeconds;
			int daysAhead = (int)(wakeSeconds / 86400f);
			float dayTime = wakeSeconds - (float)daysAhead * 86400f;
			int hour = (int)(dayTime / 3600f);
			int minute = (int)((dayTime - (float)hour * 3600f) / 60f);
			string text;
			if (daysAhead <= 0)
			{
				text = "Wake up at ";
			}
			else if (daysAhead == 1)
			{
				text = "Wake up tomorrow at ";
			}
			else
			{
				text = "Wake up in " + daysAhead + " days at ";
			}
			if (TimeTravelPlugin.UiSleepArmed && !TimeTravelPlugin.TravelActive)
			{
				// show which part A/D changes
				string hh = hour.ToString("00"), mm = minute.ToString("00");
				if (TimeTravelPlugin.EditMinutes) mm = "<u><color=#ffd24d>" + mm + "</color></u>"; else hh = "<u><color=#ffd24d>" + hh + "</color></u>";
				// one line under the time (two would cover the slider): what C found, otherwise the keys
				string line = TimeTravelPlugin.CraftNote.Length > 0 ? TimeTravelPlugin.CraftNote
					: "A/D: " + (TimeTravelPlugin.EditMinutes ? "minutes" : "hours") + " · W/S: " + (TimeTravelPlugin.EditMinutes ? "hours" : "minutes") + " · C: crafts";
				text += hh + ":" + mm + "\n<size=60%>" + line + "</size>";
			}
			else text += hour.ToString("00") + ":" + minute.ToString("00");
			object label = Traverse.Create(__instance).Field("sleptTimeText").GetValue();
			if (label != null)
			{
				Traverse.Create(label).Property("text").SetValue(text);
			}
			return false;
		}
	}

	// Lets the mod-opened sleep selection UI start a sleep even when the player
	// is not tired (RequireTiredness=false). The vanilla Sleep() refuses to
	// start unless CheckTiredness() passes; we mirror its setup but call the
	// private StartSleep directly. Only fires when UiSleepArmed is set AND the
	// vanilla sleep UI is actually on screen, so beds / alarm clocks used by
	// the player outside a mod session keep the vanilla tiredness gate.
	[HarmonyPatch(typeof(WaitingController), "Sleep", new Type[] { typeof(int) })]
	internal static class SleepBypassPatch
	{
		internal static bool Prefix(WaitingController __instance, int currentSleepSetTime)
		{
			if (!TimeTravelPlugin.UiSleepArmed || TimeTravelPlugin.RequireTiredness.Value)
			{
				return true;
			}
			WaitingUI ui = WaitingUI.instance;
			if (ui == null || !ui.waitingUIisVisible)
			{
				return true;
			}
			TimeTravelPlugin.UiSleepArmed = false;
			if (WaitingController.WaitingBlocked)
			{
				return false;
			}

			__instance.alarmEnabled = currentSleepSetTime != -1;
			Traverse t = Traverse.Create(__instance);
			t.Field("currentSleepSetTime").SetValue(currentSleepSetTime);

			PlayerStatsTiredness tiredness = PlayerStats.instance.tiredness;
			if (tiredness.currentStatus <= 0f)
			{
				// Synchronous clamp before StartSleep so the very first tick
				// cannot wake the player up.
				tiredness.currentStatus = 1f;
			}

			MethodInfo startSleep = AccessTools.DeclaredMethod(typeof(WaitingController), "StartSleep", new Type[] { typeof(float), typeof(bool), typeof(SleepEvent[]), typeof(bool), typeof(float) });
			if (startSleep == null)
			{
				TimeTravelPlugin.ModLogger.LogError("Time Travel: could not find WaitingController.StartSleep.");
				return true;
			}

			// ShowTimeSetUI already wrote quality / canBeArrested / sleepingEvents /
			// usePassoutEvents / crimeArrest; reuse them so the skip behaves exactly
			// like a vanilla alarm-clock sleep.
			float quality = t.Field("quality").GetValue<float>();
			bool canBeArrested = t.Field("canBeArrested").GetValue<bool>();
			SleepEvent[] sleepingEvents = t.Field("sleepingEvents").GetValue<SleepEvent[]>();
			bool usePassoutEvents = t.Field("usePassoutEvents").GetValue<bool>();
			float crimeArrest = t.Field("crimeArrest").GetValue<float>();
			startSleep.Invoke(__instance, new object[] { quality, canBeArrested, sleepingEvents, usePassoutEvents, crimeArrest });

			TimeTravelPlugin.TravelActive = true;
			TimeTravelPlugin.travelStartTime = Time.unscaledTime;
			TimeTravelPlugin.ModLogger.LogInfo("Time Travel: sleeping " + currentSleepSetTime + " second(s) (wake-up hour chosen, tiredness bypassed).");
			return false;
		}
	}

	// The game's addiction update returns at once while you sleep, so nothing wears off and no craving builds up.
	// This puts back only the wearing off; cravings stay as they were.
	[HarmonyPatch(typeof(PlayerStatsAddictions), "UpdateStats")]
	internal static class SleepRecoveryPatch
	{
		internal static void Postfix(PlayerStatsAddictions __instance, int sec)
		{
			if (!TimeTravelPlugin.RecoverAddictions.Value) return;
			// Sleeping only, not passing out.
			WaitingController wc = WaitingController.instance;
			if (wc == null || wc.waitingType != WaitingController.Type.Sleeping) return;

			// The game's rates are per in-game hour (negative numbers) and already follow the difficulty setting.
			float hours = sec / 3600f;
			Recover(ref __instance.AlcoholAddiction, ref __instance.AlcoholNeed, __instance.GetAlcoholAddictionChange() * hours);
			Recover(ref __instance.MushroomAddiction, ref __instance.MushroomNeed, __instance.GetMushroomAddictionChange() * hours);
			Recover(ref __instance.SmokingAddiction, ref __instance.SmokingNeed, __instance.GetSmokingAddictionChange() * hours);
			Recover(ref __instance.GamblingAddiction, ref __instance.GamblingNeed, __instance.GetGamblingAddictionChange() * hours);
		}

		private static void Recover(ref float addiction, ref float need, float change)
		{
			if (addiction <= 0f) return;
			addiction += change;
			if (addiction > 0f) return;
			addiction = 0f;
			need = 0f;   // cured: no craving left, same as the game does when awake
		}
	}

	// The game's sleep branch adds up to 5 tiredness per in-game minute while any sleep debt is left, even if the debt
	// is tiny (it adds the whole step, not what is owed). Ten minutes of sleep restore under 2, so a short sleep could
	// cost 50. Here the game sees no debt during a sleeping tick, and afterwards we charge at most what that tick
	// restored: rest never goes down, and the debt is still paid before you start to recover.
	[HarmonyPatch(typeof(PlayerStatsTiredness), "UpdateStats")]
	internal static class SleepDebtPatch
	{
		internal static void Prefix(PlayerStatsTiredness __instance, out float __state)
		{
			__state = 0f;
			if (!TimeTravelPlugin.SleepNeverTires.Value) return;
			if (WaitingController.instance == null || !WaitingController.instance.IsSleeping || __instance.sleepdebt <= 0f) return;
			__state = __instance.sleepdebt;
			__instance.sleepdebt = 0f;
		}

		internal static void Postfix(PlayerStatsTiredness __instance, float __state)
		{
			if (__state <= 0f) return;
			float paid = Mathf.Min(__state, __instance.RestRate / 60f);
			__instance.currentStatus += paid;
			__instance.sleepdebt += __state - paid;   // += keeps any debt added during this tick
		}
	}
}
