# MiHordeTraffic

Crowd pathfinding for thousands of agents, where the crowd is aware of itself.

`NavMeshAgent` gives every body its own A\* search and its own local avoidance. Avoidance is local, so a body steers around its neighbour but has no idea the bridge ahead is solid, and the whole horde marches into the same chokepoint and shoves.

This replaces both halves. One flow field expansion serves the whole crowd, and each cell is priced by how fast bodies actually cross it, so a jammed route becomes expensive and a second one opens on its own.

At 5000 bodies, same crowd, switching technique at runtime:

| | NavMeshAgent | Flow field |
| --- | --- | --- |
| mean frame | 18.68 ms | **12.08 ms** |
| median | 17.88 ms | **11.53 ms** |
| p95 | 23.28 ms | **15.97 ms** |

Editor numbers with collections checks on.

Video: https://www.youtube.com/watch?v=vscjLy909bU

### Optional: animating the crowd

This package moves the crowd and works on its own. To animate thousands of bodies without an `Animator` on each, add the pair that fits your game:

| Your game | Bakes and plays the animations | Connects them to this crowd |
| --- | --- | --- |
| **3D** | [MiVertexAnimation](https://github.com/innocentmiau/MiVertexAnimation) | [MiHordeAnimation](https://github.com/innocentmiau/MiHordeAnimation) |
| **2D** | [MiSpritesAnimation](https://github.com/innocentmiau/MiSpritesAnimation) | [MiHordeSprites](https://github.com/innocentmiau/MiHordeSprites) |

---

## Features

- **Flow field pathfinding.** One Dijkstra expansion from the goal; every body reads the cell it stands in.
- **Congestion aware routing.** Jammed routes get expensive and the crowd reroutes itself.
- **Reactive separation.** Jobified, Burst, spatial hashed. Replaces built in local avoidance.
- **Settling.** A crowd around a target comes to rest instead of churning.
- **Runtime obstacles and gates.** Buildings block ground without re-baking; gates hold a queue until they open.
- **Shaped targets.** A box or sphere goal, so a crowd surrounds a building instead of queueing at one corner.
- **Terrain height.** Hills cost more than flat ground; ledges can be refused.
- **Top down 2D.** The same crowd on the XY plane, with walls read from 2D colliders and tilemaps, so no navmesh is needed. Or read from a NavMeshPlus navmesh, if your project already bakes one.
- **A grid that moves.** Your script can move the grid to follow the player across a map bigger than any grid worth paying for. Everything it already knew is kept.
- **Freeze and resume.** A frozen body costs nothing and still occupies its ground.
- **Runtime technique switching**, so you can measure this against stock `NavMeshAgent` on the same crowd.
- **Presets** for everything where "is 5 a lot?" has no answer, plus a scene setup tool and a live advisor.

---

## Install

Package Manager, **Install package from git URL**:

```
https://github.com/innocentmiau/MiHordeTraffic.git
```

Unity 6000.3 or newer. Pulls in Burst, Collections, Mathematics and AI Navigation, plus the built in 2D Physics and Tilemap modules.

---

## Setup

**Package Manager > Samples** has three, **Flow Field Crowd**, **Flow Field Crowd 2D** and **NavMesh Agent Crowd**. Each is self contained, so install only the one you want.

1. Bake a NavMesh.
2. **Tools > MiHordeTraffic > Set Up Scene**: adds everything missing to one manager object.
3. Assign the driver's **Target**.
4. Put **`HordeAgent`** on your entity prefab. That is the only component it needs.

**Tools > MiHordeTraffic > Check Scene** reports anything wrong, and runs automatically on play.

### 2D

For a top down 2D game on the XY plane. No navmesh is involved: walls come from your 2D colliders.

1. Put your wall colliders (a `TilemapCollider2D`, optionally with a `CompositeCollider2D`, or any other `Collider2D`) on a layer of their own, such as `Walls`.
2. **Tools > MiHordeTraffic > Set Up 2D Scene**.
3. On the driver, set **Blocking Layers** to that layer, and assign the driver's **Target**.
4. Optionally assign **Floor Tilemaps**. A cell is then ground only where a floor tile is, which handles holes and irregular map edges without walling them.
5. Put **`HordeAgent`** on a sprite prefab. Keep it, and any trigger or runtime obstacle, **off** the blocking layers, or it is baked as a wall.

The **Flow Field Crowd 2D** sample has a spawner and a target that follows the mouse.

#### 2D with NavMeshPlus

If the project already bakes a [NavMeshPlus](https://github.com/h8man/NavMeshPlus) navmesh, the grid can read that instead of colliders, so the level is not described twice. This package does not depend on NavMeshPlus. What NavMeshPlus bakes is an ordinary Unity navmesh lying on XY, and it is read through Unity's own navmesh API.

1. **Tools > MiHordeTraffic > Set Up 2D Scene (NavMeshPlus)**, or set the driver's **Ground 2D** to `NAVMESH` on an existing 2D scene.
2. Bake the NavMeshPlus **Navigation Surface** as usual. Its object must be rotated to XY (**Rotate Surface to XY** on Navigation CollectSources2d); the scene check says so if it is not.
3. Runtime obstacles must not carve the bake. Leave them without a `NavMeshModifier`, or tick **Ignore From Build** on it, and let `HordeObstacle` block them.

Blocking Layers and Floor Tilemaps are not read in this mode. The scheduler's `NAVMESH_AGENT` technique also works here: bodies' agents get `updateRotation` and `updateUpAxis` switched off, as NavMeshPlus needs.

Separation set to `XZ` (the default) is read as the ground plane, so it separates on XY in a 2D scene without changing anything. **Facing 2D** on the mover decides what a sprite does with its heading: `NONE` (the default, for sprites animated per direction), `FLIP_X`, or rotating about Z.

A `NavMeshAgent` is **not** required. `HordeEntity` is optional, for `NavMeshAgent` pathing instead of the field.

```csharp
HordeFlowFieldDriver.Instance.SetTarget(transform);   // move the whole crowd's goal
agent.Freeze();                                       // stop one, keep its place in the crowd
agent.Resume();
agent.SetSpeed(4f);
```

---

## Targets

The driver's **Target** is a point by default: one cell is seeded and the whole crowd walks to it. Right for chasing a player, wrong for anything with a footprint, where it leaves a building mobbed on one face and untouched on the other three.

Put **`HordeTarget`** on the target to give it a size.

| Shape | Bodies arrive |
| --- | --- |
| `POINT` | at one cell (default when there is no component) |
| `BOX` | along its edges |
| `SPHERE` | around its rim |

**Size** comes from a `Collider` if you leave it at zero. The whole edge is seeded at once, so bodies approach from whichever side they came from. It costs nothing extra: the expansion still settles each cell once.

**Arrive Radius** and attack range are measured from the **edge** of the shape, not its centre.

### Solid targets

Add a **`HordeObstacle`** set to `SOLID` alongside it so bodies cannot be pushed inside. Steps into blocked ground are refused whether a body walked there or was shoved, so the crowd packs against the wall and slides along it.

The field seeds the first walkable ring **around** the building, so it still routes correctly with its own cells blocked.

Keep **Arrive Radius** and attack range above the driver's **Obstacle Clearance**. Clearance decides how close a body can physically get; if range is smaller than that, nothing ever arrives and nothing ever attacks, with nothing in the console to say why.

---

## Spawning

```csharp
if (HordeSpawn.TryFind(wanted, 5f, out Vector3 spawn))
    pool.Spawn(spawn, rotation);
```

Returns the nearest cell that is on the grid, reachable, not gated and not already packed, as a point on the ground scattered inside its cell. Sampling the NavMesh yourself does not answer this, because the grid rejects ground the NavMesh accepts.

An overload takes how full a cell may already be, as a fraction of what it holds at rest.

Safe to call from anywhere: a coroutine, an event, a wave timer. If you read `GridFlowField.Density` or the mover's arrays **yourself**, call `HordeFlowMovement.Instance.CompletePending()` first, or Unity's job safety checks will throw.

---

## Obstacles

Put **`HordeObstacle`** on a building. It takes the ground under it out of the grid while enabled and gives it back when disabled. No `Update`, no per frame cost. Size comes from a `Collider` if you leave **Size** at zero.

Two speeds of effect: bodies stop walking into it **immediately**, and route around it on the **next expansion** (up to `rebuildInterval`).

**`HordeMovingObstacle`** is a separate component for things that move. It rechecks a few times a second and, by default, asks for no expansion at all. Bodies still cannot enter it, they are just not steered around it. Turn **Update Routing** on for something large enough that sliding along it will not get a body past.

Both edit the flow field, not the navmesh. Under the scheduler's `NAVMESH_AGENT` technique each body paths on the navmesh with its own agent and never reads the field, so it walks straight through them. Give the object a carving `NavMeshObstacle` as well if it has to block agents too.

### Gates

Set **Kind** to `GATE` and the ground stays routable but not walkable. The crowd paths *to* the gate and queues against it, then pours through when it opens.

Without this a closed route is simply no route, so the crowd steers straight at the goal and piles against whatever is in the way, often a wall nowhere near the door.

**Gate Penalty** on the driver is how many cells of detour a shut gate is worth. High enough that an open route always wins, finite so that when everything is shut they still queue at the nearest door.

---

## Moving the grid

For a map larger than the grid you want to pay for, keep the grid a bit bigger than the screen and move it with the player. **The package never moves it on its own.** Your script decides when:

```csharp
HordeFlowFieldDriver driver = HordeFlowFieldDriver.Instance;

driver.MoveGrid(player.position);           // centres it on a point, snapped to whole cells
driver.ShiftGrid(new Vector2Int(16, 0));    // or moves it by a number of cells
```

Set the driver up for it first: turn **Fit To Level** off, and set **Bounds** to the size you want, centred where play starts.

When it moves:

- **Everything still inside is kept**: the ground, obstacles, gates, congestion and the route to the target. The crowd keeps walking without a pause, and nothing is baked again.
- **Only the strip that came into view is new.** It is sampled over the next few frames, **Cells Sampled Per Frame** at a time, so moving does not stutter. Until it is done, that strip counts as no ground. Walls have to exist there before the grid reaches them, so load map chunks a little beyond the grid's edge.
- **`HordeObstacle`s and gates are remembered**, so one that left the grid blocks again when it comes back in.
- **`GridMoved`** is raised, with how far it moved, for a minimap or anything else that cares.

Move it now and then, when the player is a fair way from the middle, rather than every frame. The **Flow Field Crowd 2D** sample has `FlowCrowd2DGridFollower`, which does exactly that.

`GridBounds`, `GridCentre`, `IsInsideGrid(position)` and `IsSamplingGrid` tell you where the grid is and whether it is ready.

### Bodies outside the grid

A body ends up outside when the grid moves away from it. **Outside Grid** on `HordeFlowMovement` decides what it does:

| | |
| --- | --- |
| `WALK_TO_GRID` (default) | walks straight at the nearest edge, through walls, then finds walkable ground once inside |
| `TELEPORT_TO_GRID` | is put on the nearest walkable cell near the edge that has a route to the target. It waits until the new strip is ready, so it never lands deeper in than it should |

To move a body yourself, for example to bring one left far behind back in front of the player, call **`HordeAgent.Teleport(position)`**. Both kinds of jump raise **`HordeAgent.Teleported`**, so anything measuring speed from movement can ignore the jump. MiHordeSprites already does.

---

## Cost on slow PCs

Add **`HordeDetail`** to the manager object. Without it the package behaves exactly as before, and disabling it switches everything below off again.

### Less work off screen

Bodies inside an area are updated every frame, exactly as without `HordeDetail`. Bodies outside it are moved and separated only every few frames (**Outside Interval**, 4 by default):

- **They keep their real speed.** A body that waited four frames walks four frames of ground when it is due.
- **No spikes.** Bodies are spread evenly over the frames, so with an interval of four a quarter of them are due on each frame.
- **Nobody sees the change.** A body that walks into the area is at full rate on that same frame. Its first step there can be a few frames long, which is what the **Margin** is for. The default of 3 units covers a body walking at 3.5 for 16 frames at 60 FPS.
- **Walls and jams still hold.** A long step is still cut up so it never crosses more than half a cell at once. Bodies that are waiting still block their cell for congestion, and still push their neighbours away.

The area is what a camera shows on the ground (`CAMERA`, the main camera if none is set), or a box you set (`BOUNDS`). Both are worked out again every frame, so a camera that jumps is followed at once.

```csharp
HordeDetail detail = HordeDetail.Instance;

detail.SetCamera(myCamera);           // or detail.SetArea(bounds), every time the box moves
detail.SetMargin(4f);
bool onScreen = detail.Contains(enemy.position);
```

### Adjusting to the PC

Turn on **Adaptive** and set **Target Frame Rate** (0 uses `Application.targetFrameRate`, or 60). While the PC cannot hold it, detail goes down one level at a time:

| Level | What changes |
| --- | --- |
| 0 | the settings as given |
| 1 | bodies outside the area are updated half as often again |
| 2 | the field rebuilds half as often |
| 3 | the field rebuilds a third as often |
| 4 | separation solves bodies inside the area every 2nd frame |
| 5 | separation solves bodies inside the area every 3rd frame |

Bodies inside the area always **move** every frame at every level. Between separation solves they keep the push they were given, so nothing jumps or stutters.

- **It does not react to one slow frame.** The average over about a second has to stay too slow for 1.5 s, and it waits 2 s after each step.
- **Going back up is a careful try.** With vSync or a frame limit, the frame time does not show how much room is left. So after holding the target for 5 s it tries one level up, and goes straight back if the frame rate drops. Each failed try doubles the wait, up to a minute.
- **It does not go down when that would not help.** If the horde is under **Minimum Share** (10%) of the frame on the main thread, the slowdown is somewhere else. With **Frame Timing Stats** on in the Player settings, a frame held up by the graphics card is recognised too.
- **Read it or set it yourself.** Use `Level`, `SetLevel(n)` (which switches Adaptive off) and `SetAdaptive(bool)`. Without an area, level 1 is skipped.

---

## Height

A step costs the real distance between two cell centres, so a hill is dearer than walking around it. Nothing to configure.

**Cost cannot forbid a climb, only price one**: a 5 m cliff costs about 5 and will always beat a 20 m detour. **Maximum Slope** is the refusal: rise over run, enforced by both the routing and the movement. `1` is 45°, matching Unity's NavMesh Max Slope. `0` (default) connects everything and only prices the climb.

It is off by default because turning it on can disconnect ground an existing map relied on.

---

## Presets

Every preset writes its values into the fields it owns, so you can see what it chose. `CUSTOM` hands them back.

<details>
<summary><b>Turn Style</b>: how fast bodies turn onto a new direction</summary>

| | `headingTurnRate` | `turnSpeed` | Time to reverse | Feels like |
| --- | --- | --- | --- | --- |
| `HEAVY` | 1.5 | 6 | ~2 s | something large, with momentum |
| `NATURAL` | 3.5 | 12 | ~0.9 s | a person changing their mind mid stride |
| `AGILE` | 7 | 18 | ~0.45 s | something quick and light |
| `INSTANT` | 20 | 40 | immediate | can look robotic in a crowd |

</details>

<details>
<summary><b>Agility</b>: how quickly bodies reach walking pace and give up when blocked</summary>

| | `acceleration` | `deceleration` | `stallFraction` | Time to walking pace |
| --- | --- | --- | --- | --- |
| `SLUGGISH` | 3 | 8 | 0.5 | ~1.2 s |
| `NATURAL` | 10 | 25 | 0.5 | ~0.35 s |
| `BRISK` | 25 | 50 | 0.6 | ~0.14 s |
| `INSTANT` | 200 | 200 | 0.9 | none |

</details>

<details>
<summary><b>Crowd Pressure</b>: how much bodies ease off approaching a full cell</summary>

| | `comfortableFill` | `jamFill` | `minimumSpeedFraction` |
| --- | --- | --- | --- |
| `IGNORE` | off | off | off |
| `POLITE` | 0.75 | 1.1 | 0.5 |
| `BALANCED` | 0.5 | 0.95 | 0.25 |
| `STRICT` | 0.3 | 0.8 | 0.1 |

</details>

<details>
<summary><b>Congestion Response</b>: how far the crowd will detour around itself</summary>

| | `maximumCost` | `riseSmoothing` | `fallSmoothing` | `progressSmoothing` | `costBlurRadius` |
| --- | --- | --- | --- | --- | --- |
| `OFF` | routes purely on distance | | | | |
| `SUBTLE` | 8 | 3 | 1 | 3 | 2 |
| `BALANCED` | 30 | 5 | 2 | 4 | 1 |
| `AGGRESSIVE` | 60 | 8 | 1 | 6 | 1 |

</details>

<details>
<summary><b>Refresh Rate</b>: how eagerly the field is rebuilt when the target moves</summary>

| | `rebuildInterval` | `rebuildDistance` | `minimumRebuildInterval` |
| --- | --- | --- | --- |
| `LAZY` | 0.5 | 3 | 0.2 |
| `BALANCED` | 0.25 | 1 | 0.05 |
| `RESPONSIVE` | 0.15 | 1 | 0.033 |
| `IMMEDIATE` | 0.05 | 0.5 | 0 |

</details>

---

## Settings reference

<details>
<summary><b>Every field, with its unit</b></summary>

| Field | Unit | What it is |
| --- | --- | --- |
| `cellSize` | metres | The biggest cost lever. Doubling it quarters cell count, rebuild time and per frame congestion cost |
| `sampleAccuracy` | 0 to 1 | How closely a cell must sit on the NavMesh. 1 is on it or not; lower lets bodies clip walls |
| `edgeClearance` | metres | Bake erosion. Usually 0, since the NavMesh agent radius inset already did it |
| `obstacleClearance` | metres | Margin blocked around a runtime obstacle. Roughly a body radius |
| `maximumSlope` | rise / run | Above this two cells stop being connected. 1 is 45°, 0 is no limit |
| `gatePenalty` | cells | How many cells of detour a shut gate is worth |
| `arriveRadius` | metres | Where a body counts as arrived |
| `arriveTaper` | metres | The distance it eases to a stop over |
| `separationRadius` | metres | Room a body wants around itself |
| `overlapTolerance` | fraction of radii | How deep bodies may overlap before anything pushes. Zero never fully settles |
| `updatesPerSecond` | per second | How often separation solves. 0 is every frame |

</details>

<details>
<summary><b>Settling</b>: what to change when a crowd churns or freezes</summary>


| Field | Default | Raise it to | Lower it to |
| --- | --- | --- | --- |
| `stallSettleDelay` | `.5` s | Let bodies fight for their route longer | Calm a jam sooner. Zero switches it off |
| `settledDriveScale` | `.25` | Keep queues moving | Kill churn harder. Zero makes anything that gives up permanent |
| `settledPushScale` | `.15` | Let settled bodies ooze apart faster | Hold formation harder |
| `blockingNeighbours` | `3` | Pack tighter, churn more | Spread the stop further out |
| `settledHoldTicks` | `8` | Steadier at a crowd's edge | React sooner, flicker more |

</details>

---

## Diagnostics

Quitting play mode logs a session report: frame time distribution, field size, rebuild count and latency, and a per phase breakdown of what the package cost the main thread.

**Read the renderer before you tune the crowd.** Simulation cost per body is flat; rendering cost is not, and a crowd that settles is a crowd piled into one place. A test reading 30 ms a frame at 5000 bodies had 2.4 ms of this package in it. The rest was a prefab missing its `LODGroup`.

Three rows worth knowing:

- **`counted`** is what the package cost the frame. Rows overlap, so it is a ceiling, not a sum.
- **`congestion N tracked, M at peak`** is how many cells the congestion pass walks. Far above the body count means the trail behind the crowd is the cost.
- **worst frames** keeps the frames that cost *this package* the most, with each one's breakdown, and says when a spike was mostly not this package. Set by **Worst Frames Tracked** on the scheduler.

Markers are stripped from non development builds, and the report says so rather than reporting zero.

**Tools > MiHordeTraffic > Check Scene** and the live advisor catch the common misconfigurations.

---

## Limitations

- **One walkable surface per column.** No stacked floors or bridges over ground.
- **Top down 2D only.** 2D runs on the XY plane as a floor seen from above. Side view platformers, where gravity pulls along Y, are not something a flow field over a floor describes.
- **One goal at a time.** The whole crowd expands from a single target, though that target can have a shape.
- **No routing to unreachable goals.** A crowd sealed off from the target holds position rather than walking to the closest point it can reach. **Unreachable Goal** switches it back to pressing towards the target.
- **Baked walkability.** Level geometry changes need a re-bake, or for the part that comes into view, a grid move. Runtime obstacles need neither.

---

## Roadmap

- Layered grid, for surfaces above each other
- Multiple goals, one field each, sharing the grid
- Walk to the nearest reachable point when the goal is cut off
- Incremental expansion instead of full rebuilds
- Development build profiling

---

## Licence

MIT. See `LICENSE.md`.
