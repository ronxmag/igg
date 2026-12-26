# Our change to Wine in GodsWar.app
**What:** Wine's desktop process keeps normal priority. **By us, 25 December 2026. Licence of the change: LGPL 2.1 or later, as Wine** (`licences/`).

**Files changed** (five bytes in each; `patch_explorer.py APP`, with `--check` and `--undo`):
- `Contents/SharedSupport/wine/lib/wine/x86_64-windows/explorer.exe`
- `Contents/SharedSupport/wine/lib/wine/i386-windows/explorer.exe`

**In the source:** `programs/explorer/desktop.c`, the first two calls in `manage_desktop()`:
```diff
-    SetPriorityClass( GetCurrentProcess(), IDLE_PRIORITY_CLASS );
-    SetThreadPriority( GetCurrentThread(), THREAD_PRIORITY_IDLE );
+    SetPriorityClass( GetCurrentProcess(), NORMAL_PRIORITY_CLASS );
+    SetThreadPriority( GetCurrentThread(), THREAD_PRIORITY_NORMAL );
```
The old lines are read from the program (the Sikarugir build WS12WineCX24.0.7_7). Wine 9.0 itself does not have them (there `manage_desktop()` is at line 1013),
nor does a public WineCX copy based on 9.0. Building that file without the two calls has the same effect.

**Why:** macOS runs an idle thread at priority 0. With other programs busy it gets no processor time, the Mac display driver is never loaded, and the game has no desktop.

**Proof**, desktop only, old and new in turn, load 19 to 102: old 0 of 30 ready within 20 s, new 30 of 30 in 3.5 to 8.7 s. In the old state `ps -M` shows the
thread ready to run at priority 0 with its processor time standing still for 40 s.

**Which file is used:** the game always gets the 64-bit one, also when a 32-bit program makes Wine start the desktop. The 32-bit one was started once by hand: ready
in 3.2 s. A second idle SetThreadPriority in it (0x405c09), outside the desktop start, is left alone. Copies of explorer.exe inside a player's Wine folder don't matter.

`licences/` goes into the app as `Contents/Resources/Licences`.
