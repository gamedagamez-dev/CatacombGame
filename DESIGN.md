# SpookyGameForMe — Design Philosophy & Vertical Slice Plan

## High Concept
A claustrophobic, physics-based first-person survival horror game set in procedurally generated **Paris Catacombs**, built around a **completely diegetic UI** and **simplified physics-based acoustics**.

You are trapped underground by a police cordon. The few viable exits are held by competing factions who have no interest in letting you walk out. To survive and escape, you must orient yourself in a unique seeded tunnel network, manage scarce light and supplies, and choose whether to live light as a nomad or fortify a single defensible chamber—all while navigating shifting relationships with other underground groups.

---

## Core Design Pillars

### 1. Claustrophobic, Physics-Driven Survival Horror
- **Cramped spaces with real weight:** Low ceilings, narrow limestone corridors, crawlspaces, flooded passages, and occasional larger quarries (*salles*).
- **Tactile physics (Jolt):** Movement, carrying, and barricading are physical. Heavy objects sag, snag on tight corners, and collide loudly with stone walls.
- **Harsh survival & costly combat:** Resources (light, food/water, medicine, trade goods, ammo) are strictly limited. Firearms are rare, loud, and carry severe tradeoffs—firing a gun echoes through tunnels, draws unwanted attention, and escalates faction hostility.

### 2. Completely Diegetic UI (Zero HUD)
Every piece of player feedback exists inside the world:
- **Navigation:** Physical chalk marks left on tunnel walls, landmarks, and held tools (paper map, compass) instead of minimaps or objective markers.
- **Light & Power:** Flashlight/headlamp beam intensity and flicker communicate remaining battery directly.
- **Health & Stamina:** Conveyed through breathing, heartbeat, movement responsiveness, camera feel, and physical treatment items.
- **Faction Standing:** Read through world cues—wall tags, posture, flashlight behavior, radio chatter, or warning signs left near your camp—never reputation bars.

### 3. Simplified Physics-Based Sound (Detection & Awareness)
Acoustics serve as both a stealth hazard and the player's primary diegetic awareness tool in the dark:
- **Physical sound generation:** Sounds are triggered by real interactions—footstep speed/surface, physics object impact velocity/mass, scraping barricades, rummaging through gear, and gunfire.
- **Tunnel-aware propagation (simplified physics):** Rather than simple straight-line radius checks that ignore walls, sound attenuates heavily through solid stone and travels farther along open corridors, shafts, and junctions (using raycast/portal occlusion or path-length attenuation).
- **Bidirectional impact:**
  - **Enemy detection:** NPCs react to actual propagated sound events—investigating clattering debris, echoing sprints, or distant gunshots.
  - **Player awareness:** The player relies on the same acoustic rules to read the tunnels—hearing muffled footsteps through a wall, echoing patrol chatter down a hallway, or a distant skirmish between factions before ever seeing a flashlight beam.

### 4. Nomad vs. Fortify Trade-Off
The world forces a genuine strategic choice:
- **Nomadic play:** Travel light to squeeze through narrow crawlspaces larger patrols can't easily follow, stay mobile, and live off small hidden stashes.
- **Fortified play:** Claim a *salle* with limited choke points and physically barricade entrances using planks, grates, rubble, and improvised noise traps. Concentrating supplies in one place makes survival more stable, but turns your hideout into a high-value target if discovered.

### 5. Seeded Procedural Catacombs
- Each run/world is generated from a seed so there is no universal static map to memorize.
- Players must actively explore, mark junctions, and build their own mental and physical map of their specific catacomb network.

### 6. Dynamic Multi-Faction Ecosystem (No Static "Enemy")
Multiple groups compete for the same scarce resources and territory, each with opinions of the player that shift based on player actions (trading, bribing, trespassing, robbing, violence):
- **Police (*Cataflics*):** Enforcing the cordon and lockdowns. Can split into subfactions (e.g., routine patrols / corrupt officers open to bribes vs. hardline containment units).
- **Cultists:** Territorial over deep ossuaries and ritual sites (e.g., quiet ascetics who tolerate respectful passage vs. zealot raiders).
- **Cataphiles:** Underground explorers and dwellers (e.g., cartographers/preservationists who value trade and stealth vs. opportunistic scavengers).

*Core player approaches:* Pay off corrupt cops for supplies or passage, rob NPCs, raid camps while patrols are away, slip past contested zones via stealth, or trade with neutral dwellers.

---

## Core Gameplay Loop
1. **Orient & Map:** Enter a seeded catacomb network with limited light; mark walls and learn tunnel connections, chokepoints, and landmarks.
2. **Scavenge, Trade, or Steal:** Gather batteries, supplies, and leverage by looting unattended camps, trading with dwellers, bribing corrupt police, or risking theft/combat.
3. **Hold or Move:** Decide whether to stay light and nomadic or haul heavy physics props to fortify a chamber.
4. **Breach an Exit:** Use bribes, stealth, tools, or force to get past a faction-controlled exit and escape the cordon.

---

## Vertical Slice Roadmap (Testing Builds)
*Goal: Validate claustrophobic movement, procedural navigation, physics-based sound, and basic faction tension before building full A-Life or deep diplomacy.*

### Step 1 — Seeded Modular Catacombs Generator
- Create a small kit of modular 3D limestone chunks (narrow straight, L-bend, T-junction, low crawlspace, flooded passage, small/large *salles*, and sealed cordon exits).
- Generate connected layouts from an integer seed with guaranteed paths from player spawn to at least one exit.

### Step 2 — Simplified Physics-Based Sound System
- Build a lightweight acoustic event bus (`position`, `baseLoudness`, `soundType`) driven by player movement, physics collision impulses (`RigidBody3D` impacts), and NPC actions.
- Propagate sound using simplified wall occlusion + corridor/path attenuation so both **NPC hearing** and **player audio cues** (reverb/low-pass muffling/directional echo) obey the tunnel geometry.

### Step 3 — Diegetic Survival Kit & Physical Props
- Flashlight with battery drain (visible dimming/flicker).
- Wall chalk / physical markers for procedural navigation.
- Light inventory items (batteries, valuables/bribes) vs. heavy grabbable physics props (planks, grates, crates) for barricading doorways and narrow tunnels.

### Step 4 — Simple Faction Stubs (Pre-A-Life Testing)
- One shared NPC controller with a compact state machine: `Guard Camp -> Patrol -> Investigate Sound -> Confront / Hostile`.
- Per-faction attitude value (`Hostile / Wary / Neutral / Friendly`) shifted by simple triggers (trespassing, theft, bribery, gunfire).
- Basic camp schedules (occupied vs. away on patrol) so camp-raiding, stealth, and bribery can be playtested immediately.
