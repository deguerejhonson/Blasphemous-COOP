# Blasphemous Co-op 2.8.52 — Public beta

Explore Cvstodia with friends through Steam. Share map discoveries and story progress while keeping your own equipment and personal upgrades.

## Changes since 2.8.51

- **Archcathedral Rooftops elevator.** Both rooms share a single trip state. The server reserves the cabin before departure, respects mask unlocks and prevents competing trips. Late joiners receive the destination and current progress.
- **Trip recovery.** If the player controlling the elevator leaves while the session stays open, the server completes the trip at the reserved destination. This is the first mechanism covered by UniversalWorldSync. NPC behavior is unchanged.
- **Projectiles.** Updated moving hit detection, piercing and multi-hit behavior, and mid-flight visual changes for supported attacks.
- **Sessions.** Guests should return to the title screen on disconnect. This public package ships without DebugTools or preset F9 test recipients.

## Downloads

- **Play through Steam** — `Blasphemous-Coop-2.8.52-completa.zip`. Back up your saves, extract alongside `Blasphemous.exe`, load a save and press **F6**. The host selects **Host → Invite**. Guests select **Join** and accept the Steam invitation.
- **Standalone server** — `Blasphemous-Coop-2.8.52-Servidor-completo.zip`. Optional, requires .NET 8. Steam lobbies already include a server.

**Protocol 12.** Update all players and the standalone server if used. Version 2.8.51 uses protocol 11.

## Beta status

The elevator passed server network tests. Build 2.8.52 still needs in-game co-op testing. Please include the room, players involved, steps and logs from both sides with personal data removed when reporting issues.

Continued by **degvere**, based on [Blasphemous Multiplayer](https://github.com/BrandenEK/Blasphemous.Multiplayer) by **BrandenEK** and **EltonZhang777**. See the README and included files for full credits.
