Obenseuer Time Travel 1.3.0 (BepInEx 6 edition)
===============================================

Skip forward in game time exactly like an alarm clock, using the game's own sleep, pass-out and
danger mechanics.

Install
-------
Extract the archive into your Obenseuer folder (the one with Obenseuer.exe), so the DLL ends up at
  BepInEx\plugins\Obenseuer-TimeTravel\Obenseuer-TimeTravel.dll
Needs BepInEx 6 (be.697 or newer). Replace the old DLL when updating.

Use
---
- Press F10 to open the game's sleep-time screen and pick the hour you want to wake up at.
  The label reads "Wake up at HH:MM".
- Press ESC during the selection or while the sleep runs to wake up or cancel immediately.
- Sleep events, the arrest check and mental health still apply, as in the game's own sleep.

Config
------
BepInEx\config\JuanBerta.Obenseuer.TimeTravel.cfg
- StartTravelKey (F10): opens the sleep-time screen.
- ShowerWhileSleeping (on): sleeping under a running shower washes you for the whole sleep.
- CanBeArrested (true): allow the arrest check during the skip.
- RequireTiredness (false): when true, only skip time while you are tired enough to sleep.
