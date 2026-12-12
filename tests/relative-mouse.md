# Relative mouse handoff

Use a live Annex desktop with a game that hides and pins the pointer during camera movement. The steps below use Petit Planet. Run them in PiP and fullscreen.

1. Take control and rotate the camera. Hold Alt to reveal the game cursor. Check that it appears at the game’s restored position and that a small movement produces a small change.
2. Keep Alt down and click **Release** on the Annex toolbar. Let go of Alt in view-only mode. The game should have returned to camera mode while Annex input was disabled.
3. Click **Takeover** on the toolbar. Leave Alt untouched. Move the mouse horizontally until the hidden host pointer reaches the viewer edge. Pause, then continue in the same direction.
4. Compare a fixed landmark at the edge and after the extra movement. It must continue moving across the scene. A correctly clipped pointer can coexist with a stalled camera, so checking the clip rectangle alone misses this regression.
5. Repeat with a quick Release and Takeover. Check that Alt still reveals the cursor, that moving the hidden pointer upwards leaves the toolbar hidden, and that switching away from Annex releases host confinement.

For an absolute-input control case, take over while the game menu is open. The pointer should remain free and menu controls should respond normally.

## Game startup while Terminal has focus

1. Start in Takeover with Windows Terminal focused in the child session. Launch Petit Planet while keeping Takeover active. Wait for the title screen.
2. Move onto the Annex toolbar and outside PiP. Confirm the host cursor is visible at both locations. A guest-drawn pointer may hide the native cursor over the game itself.
3. Switch back to Terminal with the game still running. Confirm the pointer tracks the viewer position and Release is reachable. Repeat in fullscreen.
4. During camera control, hold both Shift keys together for half a second. Check that the viewer switches to view-only, confinement ends and holding the keys longer never toggles control back on.
