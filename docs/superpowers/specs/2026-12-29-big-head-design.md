# Big heads (2026-12-29)

**Want:** a fun big head mod for the arena. Owner picked "heads grow and shrink with kills and deaths, like
Valve's" over "same size for everyone".

**Approaches**
- *Game's own head size* (`CCSPlayerPawn.m_flBigHeadScale`, networked, from Valve's October 2026 Big Head
  mutator). Picked: no download, works on every agent model.
- *Workshop player models with big heads*: players must download, needs a model per agent.
- *Scaling the whole player*: not a big head, and changes the hitboxes.

**Rules** (Valve never published its formula; these are our numbers, all in `Z00fMod.json`)
- Start 1x; +1 per kill, -0.5 per death; between 0.3x and 10x (since 2026-12-30, "make it comical"; was 0.25/0.25, 0.5x to 3x). Kept across respawns, reset on map change.
- Suicides shrink. Team kills in retakes don't grow. Warmup doesn't count. Bots take part.
- Modes: ffa, gungame, hsonly, awp, retake. Never match modes or surf; switching to one turns it off.
- Switch and maximum persist in `state.json`. Admin: `!bighead on|off|reset|status|<max>`, menu ADMIN > Big heads.
- FFA points still count.

**Unknown:** whether the head hitbox grows too. Needs a player to check in game.

**Fix (2026-12-30):** first version wrote only the sizes; nobody saw big heads because the game's mode flag
(`CCSGameRules.m_nActiveMutators`, bit 0) was off. The plugin now keeps the flag on while big heads are on.
