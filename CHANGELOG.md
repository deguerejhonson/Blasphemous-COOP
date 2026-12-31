# Blasphemous Co-op 2.8.68 — Patch Notes

## Progression and Saves

- **Guest Mea Culpa upgrades.** Joining a Steam session now restores the guest’s sword level, Tears of Atonement, and skill tree. This addresses an issue that could prevent guests from buying skills in the first room. Altar use and skill purchases are also tracked individually in direct connections.
- **Item progress after a disconnect.** The guest’s personal pickups are saved during transitions where the game normally saves progress. If the connection drops before the next save, the mod attempts to save recent gains. This reduces the risk of losing items collected since the last Prie Dieu rest.

## Controls and Movement

- **Wall jump recovery.** Another player’s sword-draw animation can no longer interfere with local control locks. A recovery check also handles cases where taking a hit or being interrupted while leaving a wall leaves wall jumping unavailable.

## Combat and Enemy Visibility

- **Synchronized executions.** The knockdown is shared before the execution prompt appears. When a guest executes an enemy, the player running that room validates the action, applies the kill through the game’s native routine, and shares the result. This prevents the enemy from remaining alive on one PC after the execution.
- **WheelCarrier reappearing.** In the parry tutorial room, the tutorial and regular WheelCarrier variants now share their health and defeat state at each spawn position. This addresses the case where the regular variant could appear when returning to the room after its counterpart had already been killed.
- **Invisible enemies on room entry.** Enemies keep their initial appearance until the first visual update arrives, which now includes sprite opacity. This reduces cases where an enemy can be hit before it becomes visible.

## Co-op Difficulty

- **Health and damage scale with party size.** Each additional connected teammate adds **75% of base health and 15% of base damage** to regular enemies, special enemies, and bosses. Teammates count even when they are in different rooms. When someone joins or leaves, enemies keep the same percentage of health remaining.

## World and Exploration

- **Shared Prie Dieu rest.** Enemies and breakable objects update for players watching the room as soon as a teammate rests, including on the shrine’s first activation. The observer can see the refreshed world while the other player still has the menu open.
- **Physical shortcuts in already loaded rooms.** Synchronization now applies the position, collision, and object activation changes that open a route in the level. The review covered 20 registered passages, including the sewer ladder exit, gates, hidden walls, and mechanisms linked across rooms. This addresses cases where guests had to leave and re-enter a room for the route to open.

---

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
