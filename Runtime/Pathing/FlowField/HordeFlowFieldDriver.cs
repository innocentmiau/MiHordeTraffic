using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.AI.Navigation;
using Unity.Mathematics;
using MiHordeTraffic.Movement;
using MiHordeTraffic.Tuning;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Serialization;
using UnityEngine.Tilemaps;
using Debug = UnityEngine.Debug;

namespace MiHordeTraffic.Pathing.FlowField
{
    /*
     * Stage one of taking pathfinding off NavMeshAgent, and deliberately inert: it bakes the grid, expands the
     * field and draws it, and nothing reads it to move anything. The routing can be wrong in the editor without a
     * single agent misbehaving, which is the only sane way to bring up a pathfinding system.
     *
     * The expansion is scheduled and joined inside the same LateUpdate rather than deferred a frame. That reports
     * it as a main thread stall, which overstates what it will eventually cost, and overstating it is the right way
     * round while the question is whether this is affordable at all.
     */
    /// <summary>
    /// Bakes a walkability grid and keeps a flow field towards a target on it, without anything depending on it yet.
    /// </summary>
    /*
     * Ordered last of the three, so a rebuild lands after everything that reads the field has finished with it for
     * the frame rather than somewhere in the middle of them.
     */
    [DefaultExecutionOrder(100)]
    [DisallowMultipleComponent]
    public class HordeFlowFieldDriver : MonoBehaviour
    {

        private static HordeFlowFieldDriver _instance;

        /// <summary>
        /// The driver in the loaded scene, or null when there is none.
        /// </summary>
        public static HordeFlowFieldDriver Instance => _instance;

        /*
         * Set once per scene rather than per component, because a scene is one or the other. Every obstacle, target
         * and body converts through this driver's plane, so they cannot disagree about which way the ground faces.
         */
        [Header("Space")]
        [Tooltip("WORLD_3D walks a navmesh on the XZ floor. WORLD_2D walks a top down 2D scene on the XY plane, with walls taken from 2D colliders.")]
        [SerializeField] private HordeSpace space = HordeSpace.WORLD_3D;

        [Header("Grid")]
        /*
         * Fitting to the navmesh itself rather than to a surface volume or a hand typed box, because those two
         * describe where somebody intended the walkable ground to be and the triangulation describes where it
         * actually is. Every confusing result in this system so far has come from that gap: bodies spawning onto
         * real navmesh the grid had never heard of, then standing still forever because every step they could take
         * failed a walkability test against cells that did not exist.
         */
        /*
         * A 2D scene on PHYSICS_2D has no navmesh to fit to, and the nearest thing to one is the floor tilemaps, or
         * failing those the walls, since the walls of a top down level are what enclose it. On NAVMESH it fits to the
         * NavMeshPlus navmesh exactly as 3D does.
         */
        [Tooltip("Fit the grid to the level. 3D and 2D NAVMESH fit to the baked navmesh. 2D PHYSICS_2D fits to the Floor Tilemaps, or to the colliders on the Blocking Layers when there are none. Off uses Bounds.")]
        [FormerlySerializedAs("fitToNavMesh")]
        [SerializeField] private bool fitToLevel = true;
        [SerializeField, Min(0f)] private float fitMargin = 2f;
        [SerializeField] private NavMeshSurface surface;
        [SerializeField] private Bounds bounds = new Bounds(Vector3.zero, new Vector3(100f, 10f, 100f));
        [Tooltip("Metres across one grid cell. Smaller is more precise routing and quadratically more memory and rebuild time.")]
        [SerializeField, Min(.1f)] private float cellSize = 1f;
        [Tooltip("Metres above and below a cell centre to look for the navmesh when baking. In 2D NAVMESH this is distance in Z from the navmesh.")]
        [SerializeField, Min(.1f)] private float sampleHeight = 4f;
        /*
         * Zero by default now, because with Sample Accuracy at one it is asking for something the navmesh has
         * already done. Unity insets a navmesh by the agent radius it was baked for, from walls and from ledges
         * alike, so a cell that only exists because its centre is on the navmesh is a cell that centre already fits
         * on. Eroding again applies the same clearance twice and takes real ground away for it, which on a corridor
         * a couple of cells wide takes the middle out.
         *
         * Worth raising only when bodies are wider than the agent the navmesh was baked for, which is the one case
         * the inset does not cover, and worth checking those two numbers against each other before assuming it.
         */
        [Tooltip("Metres a cell must be from unwalkable ground to count as walkable. Usually 0: with Sample Accuracy at 1 the navmesh's own agent radius inset already did this. Raise it only if bodies are wider than the agent the navmesh was baked for.")]
        [SerializeField, Min(0f)] private float edgeClearance = 0f;

        /*
         * The same idea for structures put down at runtime, and a genuinely different number, which is why it is no
         * longer the same field. Nothing insets a building: the navmesh has never heard of it, so what the bake
         * did for walls has not been done here and there is nothing to be redundant with.
         *
         * Without it a footprint blocks the cells it covers and no more, so a body can stand with its centre in the
         * cell next door and the last part of a cell between it and the wall. At a metre a cell that is about half
         * a metre of gap for a body that wants half a metre of room, which is touching.
         */
        [Tooltip("Metres blocked around a runtime obstacle on top of its own footprint, so bodies do not stand against a building. Roughly a body radius.")]
        [SerializeField, Min(0f)] private float obstacleClearance = .5f;

        /*
         * The bake asks the navmesh for the nearest surface to each cell centre, and that call answers however far
         * away it has to look. What decides whether a cell is walkable is therefore not the hit but how far it
         * landed from the centre that asked, and that distance is this.
         *
         * At one it is on the navmesh or it is not. Lower accepts cells near it, which grows the walkable area past
         * every navmesh edge in the level and is where bodies standing inside walls come from. It stays adjustable
         * because the strict answer shrinks the walkable area at every edge by whatever part of a cell hangs off
         * the navmesh, and a corridor already a cell or two wide can lose its middle to that.
         */
        [Tooltip("How closely a cell must sit on the navmesh to count as walkable. 1 accepts only cells whose centre is on it. Lower grows the grid past the navmesh edge and lets bodies clip walls.")]
        [SerializeField, Range(0f, 1f)] private float sampleAccuracy = 1f;
        [SerializeField] private bool bakeOnStart = true;

        /*
         * Sampling is a call into the engine per cell on the main thread, so a large strip all at once is a hitch on the
         * frame the grid moves. Spread out, the new ground arrives a few frames later instead, at the far edge of the grid
         * where nothing is standing yet.
         */
        [Tooltip("Only used when a script moves the grid. Most new cells to sample in one frame, so moving it does not stutter. 0 samples them all on the frame it moves.")]
        [SerializeField, Min(0)] private int cellsSampledPerFrame = 4096;

        /*
         * Only read in 2D. Default rather than everything, because everything would include whatever layer the
         * bodies themselves are on, and a crowd standing on the map when it is baked would carve itself out of it.
         */
        [Header("2D")]
        [Tooltip("WORLD_2D only. PHYSICS_2D reads walls from 2D colliders and needs no navmesh. NAVMESH reads a navmesh baked by NavMeshPlus on the XY plane.")]
        [SerializeField] private HordeGround2D ground2D = HordeGround2D.PHYSICS_2D;

        [Tooltip("WORLD_2D with PHYSICS_2D only. Layers whose 2D colliders are walls. Keep the bodies, triggers and runtime obstacles off these layers.")]
        [SerializeField] private LayerMask blockingLayers = 1;

        [Tooltip("WORLD_2D with PHYSICS_2D only. When set, a cell is only ground where one of these tilemaps has a tile. Leave empty to treat the whole grid area as ground except where walls are.")]
        [SerializeField] private Tilemap[] floorTilemaps = new Tilemap[0];

        [Header("Field")]
        [SerializeField] private Transform target;

        /*
         * The three numbers under this cannot be read separately. An interval of a quarter second says nothing
         * about how quickly the crowd reacts until you also know that it expands early when the goal moves, and
         * how far it has to move, and how often that is allowed. Choosing them together is the only way any of
         * them means anything.
         */
        [Tooltip("How eagerly the field is rebuilt when the target moves. CUSTOM to edit the three numbers by hand.")]
        [SerializeField] private HordeFieldRefresh refreshRate = HordeFieldRefresh.BALANCED;
        /*
         * The longest the field may go without being expanded, which is what keeps it fresh while the target stands
         * still and everything is already correct. It is a ceiling rather than a schedule: waiting out a quarter of
         * a second before noticing that the goal has moved is most of what makes a crowd look slow to react, and
         * spending the same expansion four times a second on a target that has not moved buys nothing at all.
         */
        [Tooltip("Owned by Refresh Rate. Seconds the field may go unexpanded while the target sits still.")]
        [SerializeField, Min(0f)] private float rebuildInterval = .25f;

        /*
         * How far the goal may drift before the field is expanded early. Below a cell there is nothing to redraw,
         * since every body would read the same direction out of the same cell it read last time.
         */
        [Tooltip("Owned by Refresh Rate. Metres the goal may drift before expanding early. Below one cell there is nothing to redraw.")]
        [SerializeField, Min(0f)] private float rebuildDistance = 1f;

        /*
         * And how often that is allowed to happen, so a target moving quickly cannot ask for an expansion every
         * frame. Without it a sprinting target turns a cost paid four times a second into one paid sixty times.
         */
        [Tooltip("Owned by Refresh Rate. Seconds between expansions, so a fast target cannot ask for one every frame.")]
        [SerializeField, Min(0f)] private float minimumRebuildInterval = .05f;

        /*
         * Gradient by default. Stepping to the cheapest neighbour is marginally cheaper and locks the whole crowd
         * onto eight headings, which is correct for a game built on a grid and reads as robotic in one that is not.
         */
        [SerializeField] private FlowDirectionMode directionMode = FlowDirectionMode.GRADIENT;

        /*
         * Off by default, because switching it on can disconnect ground an existing map was relying on and that is
         * not a thing to do to somebody without being asked. The height cost below it needs no setting and is
         * always on: it only ever makes a climb cost more than the flat route it was already being compared
         * against, which is the answer everyone expected in the first place.
         */
        [Tooltip("Rise over run above which two cells stop being connected, so a crowd cannot walk off a ledge as though it were a step. 1 is 45 degrees, which is Unity's own navmesh limit. 0 leaves everything connected and only prices the climb.")]
        [SerializeField, Min(0f)] private float maximumSlope = 0f;

        /*
         * How many cells of walking a shut gate is worth, which is the whole of what makes a crowd wait at one
         * rather than walk round to a way that is not there.
         *
         * High so that any genuinely open route wins, and finite so that when every route is shut the crowd still
         * gets an answer. That answer is the nearest door, which is the point: with nothing routable at all a
         * crowd falls back to steering at the goal and presses against whatever lies between, and a mountain is as
         * likely to be in the way as the gate.
         */
        [Tooltip("How many cells of detour a closed gate is worth. High enough that any open route wins, finite so that when every route is shut the crowd still queues at the nearest gate.")]
        [SerializeField, Min(1f)] private float gatePenalty = 100f;

        /*
         * A centimetre, squared. Below it a goal has not moved, it is being described by a float.
         */
        private const float STATIONARY_EPSILON_SQUARED = .0001f;

        /*
         * Past this the expansion stops being something that fits in a frame. It is a soft line and it is meant to
         * be: the number is here so the bake can say what the grid will cost before anyone profiles it, rather than
         * to stop anyone building a big one.
         */
        private const int LARGE_GRID_CELLS = 250000;

        private readonly GridFlowField _field = new GridFlowField();

        private readonly List<HordeBlockRequest> _blocks = new List<HordeBlockRequest>();

        /*
         * Every block that is still in force, so it can be laid again on cells it covers that were not in the grid when it
         * arrived: ground that comes into view when the grid moves, or a whole grid baked again.
         */
        private readonly List<HordeBlockRequest> _activeBlocks = new List<HordeBlockRequest>();

        private IHordeWalkabilitySource _sampler;

        private double _totalMilliseconds;
        private int _builds;
        private float _countdown;
        private float _sinceRebuild;
        private float3 _lastGoal;
        private bool _hasLastGoal;
        private long _buildStart;
        private bool _dirty = true;
        private bool _costsChanged;
        private float _rebuildScale = 1f;
        private Transform _shapeSource;
        private HordeTarget _shape;

        /// <summary>
        /// Raised after a script moves the grid, with the driver and how far it moved in world units.
        /// </summary>
        public event Action<HordeFlowFieldDriver, Vector3> GridMoved;

        /// <summary>
        /// Whether something else is calling Rebuild, in which case the driver stops doing it on its own.
        /// </summary>
        public bool Driven { get; set; }

        /// <summary>
        /// The field being maintained.
        /// </summary>
        public GridFlowField Field => _field;

        /// <summary>
        /// Whether this scene is 3D on XZ or top down 2D on XY.
        /// </summary>
        public HordeSpace Space => space;

        /// <summary>
        /// What a 2D scene's bake reads for ground. Ignored in 3D.
        /// </summary>
        public HordeGround2D Ground2D => ground2D;

        /*
         * The one question the scheduler and the scene check actually have about the level, asked in one place so the
         * two cannot answer it differently. A 3D scene always walks a navmesh, and a 2D one does when NavMeshPlus baked it.
         */
        /// <summary>
        /// Whether the ground comes from a baked navmesh, which is what a NavMeshAgent needs to walk on.
        /// </summary>
        public bool WalksNavMesh => space == HordeSpace.WORLD_3D || ground2D == HordeGround2D.NAVMESH;

        /// <summary>
        /// Layers whose 2D colliders the 2D bake treats as walls.
        /// </summary>
        public LayerMask BlockingLayers => blockingLayers;

        /// <summary>
        /// Whether any floor tilemap is assigned for the 2D bake.
        /// </summary>
        public bool HasFloorTilemaps
        {
            get
            {
                for (int i = 0; i < floorTilemaps.Length; i++)
                    if (floorTilemaps[i]) return true;

                return false;
            }
        }

        /*
         * Everything the grid reads or writes is in grid space, with the ground on XZ. Whatever arrives from the world
         * is converted through this on the way in, and whatever goes back out is converted through it on the way out.
         */
        /// <summary>
        /// The conversion between world space and grid space for this scene.
        /// </summary>
        public HordePlane Plane => HordePlane.For(space);

        /// <summary>
        /// What the field expands from.
        /// </summary>
        public Transform Target => target;

        /// <summary>
        /// How many cells the bake found walkable.
        /// </summary>
        public int WalkableCells => _field.WalkableCells;

        /// <summary>
        /// How many cells the grid holds in total.
        /// </summary>
        public int TotalCells => _field.IsBaked ? _field.Grid.Count : 0;

        /*
         * Wall clock rather than main thread time, and the distinction matters now that the two are not the same
         * number. The expansion runs on a worker across however many frames it needs, so what this measures is how
         * long the field takes to arrive, which is how stale it is allowed to get. What it costs the frame is the
         * Pathing.FlowField row of the phases table, and on any grid worth asking about that row is nearly zero.
         */
        /// <summary>
        /// Average time from an expansion being scheduled to it being promoted, which is the field's latency rather than its cost.
        /// </summary>
        public double AverageBuildMilliseconds => _builds == 0 ? 0d : _totalMilliseconds / _builds;

        /// <summary>
        /// How many rebuilds have run.
        /// </summary>
        public int Builds => _builds;

        /// <summary>
        /// Who the field expands from.
        /// </summary>
        /// <param name="value">The transform to route towards.</param>
        public void SetTarget(Transform value) => target = value;

        /// <summary>
        /// How the cost field is turned into directions.
        /// </summary>
        public FlowDirectionMode DirectionMode => directionMode;

        /// <summary>
        /// Switches how directions are derived, taking effect on the next rebuild.
        /// </summary>
        /// <param name="value">The mode to use.</param>
        public void SetDirectionMode(FlowDirectionMode value) => directionMode = value;

        [ContextMenu("Bake Grid")]
        public void BakeGrid()
        {
            Bounds area = Plane.ToGrid(ResolveBounds());

            Stopwatch watch = Stopwatch.StartNew();
            _field.Bake(area, cellSize, CreateWalkabilitySource(), edgeClearance, Plane);
            _sampler = null;

            // A bake starts from bare ground, so everything still standing is laid on it again.
            for (int i = 0; i < _activeBlocks.Count; i++)
                _field.ApplyBlock(_activeBlocks[i].Area, obstacleClearance, 1, _activeBlocks[i].Kind);

            watch.Stop();

            ClearStats();

            /*
             * A fresh bake is a different grid, so whatever the field holds describes ground that may not be there
             * any more and the next interval has to expand rather than decide nothing changed.
             */
            _dirty = true;

            Debug.Log($"[MiHordeTraffic] Baked {_field.Grid.Width}x{_field.Grid.Height} grid at {cellSize}m over {area.size.x:F0}x{area.size.z:F0} in {watch.Elapsed.TotalMilliseconds:F1} ms, {_field.WalkableCells} of {_field.Grid.Count} cells walkable ({_field.WalkableFraction:P0}), sample accuracy {sampleAccuracy:F2}.");

            /*
             * A grid that is mostly not walkable is nearly always bounds that do not match the floor, and Unity's
             * Bounds drawer showing Extent rather than Size makes doubling them by accident easy. Every one of
             * those cells is memory and a neighbour check in every expansion, for ground that does not exist.
             */
            if (_field.WalkableFraction < .5f)
                Debug.LogWarning($"[MiHordeTraffic] Only {_field.WalkableFraction:P0} of the grid is walkable. The bounds are probably larger than the floor. Note the inspector shows Extent, which is half the size.", this);

            WarnAboutGridSize(area);
        }

        /*
         * Said at bake time because that is the only moment anyone is looking, and because the number that decides
         * this is not one the inspector shows. Cell Size looks like a quality setting and behaves like a quadratic
         * cost: a kilometre of map at one metre is a million cells, and doubling the cell size quarters everything
         * downstream of it, the expansion, the memory and the bake itself.
         *
         * A warning rather than a clamp. A grid this size is a legitimate thing to want, it is just no longer
         * something that finishes inside a frame, and since the expansion runs across frames now that is a choice
         * rather than a fault. What it must not be is a surprise.
         */
        /// <summary>
        /// Says how much the grid just baked is going to cost, and what cell size would bring it back down.
        /// </summary>
        /// <param name="area">The area the grid was baked over.</param>
        private void WarnAboutGridSize(Bounds area)
        {
            int count = _field.Grid.Count;

            if (count <= LARGE_GRID_CELLS) return;

            /*
             * Rounded up to a half metre, because a suggestion of 3.17 metres reads as a calculation rather than as
             * a setting somebody should type in.
             */
            float suggested = cellSize * math.sqrt((float)count / LARGE_GRID_CELLS);
            suggested = math.ceil(suggested * 2f) * .5f;

            Debug.LogWarning(
                $"[MiHordeTraffic] The grid is {_field.Grid.Width}x{_field.Grid.Height}, which is {count:N0} cells at {cellSize}m over {area.size.x:F0}x{area.size.z:F0}. " +
                $"Expansion cost grows with the cell count, so this one runs across several frames rather than inside one. " +
                $"That is handled, the rebuild is asynchronous and the crowd reads the previous field while it runs, but it also costs memory and bake time. " +
                $"Cell Size {suggested}m would bring it to about {(int)(area.size.x / suggested) * (int)(area.size.z / suggested):N0} cells. " +
                $"Keep the cell size at or below the width of the narrowest gap bodies have to path through.",
                this);
        }

        /*
         * New every bake, because each one is configured with whatever the inspector says at that moment and holds
         * nothing worth keeping between bakes.
         */
        private IHordeWalkabilitySource CreateWalkabilitySource() => WalksNavMesh
            ? new NavMeshWalkability(Plane, sampleHeight, NavMesh.AllAreas, sampleAccuracy)
            : new Physics2DWalkability(Plane, blockingLayers, floorTilemaps, sampleAccuracy);

        /// <summary>
        /// Works out what area the grid should cover in world space, preferring the level's own extent.
        /// </summary>
        /// <returns>The area to bake.</returns>
        private Bounds ResolveBounds()
        {
            if (!WalksNavMesh) return fitToLevel && TryFitTo2DLevel(out Bounds level) ? level : bounds;

            if (fitToLevel && TryFitToNavMesh(out Bounds fitted)) return fitted;

            /*
             * The surface field is Unity's own NavMeshSurface, and a NavMeshPlus scene has NavMeshPlus's surface instead,
             * which is a different type this package does not reference. A 2D scene that is not fitting uses Bounds.
             */
            if (space == HordeSpace.WORLD_2D) return bounds;

            if (surface) return new Bounds(surface.transform.TransformPoint(surface.center), surface.size);

            return bounds;
        }

        /*
         * CalculateTriangulation hands back every vertex of the baked navmesh, which is the only description of the
         * walkable world that cannot disagree with itself. It allocates and it is not cheap, so it belongs here in
         * the bake and nowhere near a frame.
         */
        private bool TryFitToNavMesh(out Bounds fitted)
        {
            fitted = default;

            NavMeshTriangulation triangulation = NavMesh.CalculateTriangulation();

            if (triangulation.vertices == null || triangulation.vertices.Length == 0) return false;

            fitted = new Bounds(triangulation.vertices[0], Vector3.zero);

            for (int i = 1; i < triangulation.vertices.Length; i++)
                fitted.Encapsulate(triangulation.vertices[i]);

            /*
             * Grown outwards so the cells along an edge have their centres over navmesh rather than just past it.
             * A body walking to the very edge otherwise finds the cell it is standing in marked unwalkable.
             *
             * Grown in grid space, because a NavMeshPlus navmesh lies on XY and the margin belongs on the ground axes
             * whichever way the ground faces. Expanding the world box as if it were 3D thickened a flat 2D level in Y and
             * Z, which is one ground axis too few and a depth axis the bake then searched for nothing.
             */
            Bounds grid = Plane.ToGrid(fitted);
            grid.Expand(new Vector3(fitMargin * 2f, math.max(grid.size.y, 4f), fitMargin * 2f));
            fitted = Plane.ToWorld(grid);

            return true;
        }

        /*
         * Floor tilemaps first, because they are the level's own statement of where ground is. The walls are the
         * fallback, since in a top down level the walls are what enclose it, and a margin past them costs a ring of
         * cells that bake as blocked and is the difference between a wall at the very edge being seen or not.
         *
         * Bounds are compressed before they are read. A tilemap remembers the largest area it ever had tiles in, so a
         * level that was painted big and trimmed back would otherwise bake a grid over every erased tile.
         */
        private bool TryFitTo2DLevel(out Bounds fitted)
        {
            fitted = default;
            bool found = false;

            for (int i = 0; i < floorTilemaps.Length; i++)
            {
                Tilemap floor = floorTilemaps[i];

                if (!floor) continue;

                floor.CompressBounds();

                if (floor.cellBounds.size.x == 0 || floor.cellBounds.size.y == 0) continue;

                Bounds world = WorldBoundsOf(floor);

                if (found) fitted.Encapsulate(world);
                else fitted = world;

                found = true;
            }

            if (!found)
            {
                Collider2D[] colliders = FindObjectsByType<Collider2D>(FindObjectsSortMode.None);

                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider2D collider = colliders[i];

                    if (!collider.enabled || collider.isTrigger || (blockingLayers.value & (1 << collider.gameObject.layer)) == 0) continue;

                    if (found) fitted.Encapsulate(collider.bounds);
                    else fitted = collider.bounds;

                    found = true;
                }
            }

            if (!found) return false;

            fitted.Expand(new Vector3(fitMargin * 2f, fitMargin * 2f, 0f));

            return true;
        }

        private static Bounds WorldBoundsOf(Tilemap tilemap)
        {
            Bounds local = tilemap.localBounds;
            Vector3 scale = tilemap.transform.lossyScale;

            return new Bounds(tilemap.transform.TransformPoint(local.center), Vector3.Scale(local.size, new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z))));
        }

        [ContextMenu("Clear Stats")]
        public void ClearStats()
        {
            _totalMilliseconds = 0d;
            _builds = 0;
        }

        private void Awake()
        {
            ApplyRefreshRate();

            _instance = _instance ? _instance : this;
        }

        /*
         * Applied unconditionally rather than only on change, so a preset stays in charge of the fields it owns
         * for as long as it is selected. Editing one of them by hand snapping back is the inspector saying so.
         */
        private void OnValidate() => ApplyRefreshRate();

        private void ApplyRefreshRate()
        {
            switch (refreshRate)
            {
                case HordeFieldRefresh.LAZY:
                    rebuildInterval = .5f;
                    rebuildDistance = 3f;
                    minimumRebuildInterval = .2f;
                    break;

                case HordeFieldRefresh.BALANCED:
                    rebuildInterval = .25f;
                    rebuildDistance = 1f;
                    minimumRebuildInterval = .05f;
                    break;

                case HordeFieldRefresh.RESPONSIVE:
                    rebuildInterval = .15f;
                    rebuildDistance = 1f;
                    minimumRebuildInterval = .033f;
                    break;

                case HordeFieldRefresh.IMMEDIATE:
                    rebuildInterval = .05f;
                    rebuildDistance = .5f;
                    minimumRebuildInterval = 0f;
                    break;
            }
        }

        private void Start()
        {
            if (bakeOnStart) BakeGrid();
        }

        private void OnDestroy()
        {
            _field.Dispose();

            if (_instance == this) _instance = null;
        }

        private void LateUpdate()
        {
            /*
             * Polled here as well as inside Rebuild, because a driven driver has its Rebuild called from the path
             * scheduler and a scheduler that goes away would otherwise leave the last expansion in flight for good.
             */
            /*
             * New ground is sampled before anything else, so on the frame it is finished the expansion below can already
             * route across it.
             */
            SampleNewCells();

            if (Driven) TryPromoteBuild();
            else Rebuild(Time.deltaTime);

            ApplyPendingBlocks();
        }

        /*
         * Called by anything that changes what the expansion would produce, which the driver has no way to notice
         * on its own: congestion writing new costs, or a game blocking ground when a building goes up.
         */
        /// <summary>
        /// How closely a cell has to sit on the navmesh to be baked as walkable, from nearby at zero to on it at one.
        /// </summary>
        public float SampleAccuracy => sampleAccuracy;

        /// <summary>
        /// Seconds the field may go unexpanded while the target sits still, which is also the longest it should take to expand.
        /// </summary>
        public float RebuildInterval => rebuildInterval;

        /// <summary>
        /// Metres blocked around a runtime obstacle on top of its own footprint.
        /// </summary>
        public float ObstacleClearance => obstacleClearance;

        /// <summary>
        /// Rise over run above which two cells stop being connected, or zero when every pair is connected.
        /// </summary>
        public float MaximumSlope => maximumSlope;

        /// <summary>
        /// Says the ground changed, so the field is rebuilt as soon as the minimum interval allows rather than at the next interval.
        /// </summary>
        public void MarkDirty() => _dirty = true;

        /*
         * Kept apart from MarkDirty because the two want different timing. Ground that changes is something somebody did, usually
         * while watching, so it rebuilds at once. Congestion costs change a little every frame for as long as there is a crowd, and
         * treating that as dirty rebuilt the field every frame whatever the refresh rate said: sixty a second at sixty frames, even
         * with two bodies on the map. New costs only stop the next regular rebuild from being skipped as having nothing to change.
         */
        /// <summary>
        /// Says the traversal costs changed, so the next regular rebuild goes ahead even when the goal has not moved.
        /// </summary>
        public void MarkCostsChanged() => _costsChanged = true;

        /*
         * Set by HordeDetail when the PC cannot hold its frame rate. Scales the two intervals and leaves the distance alone, so a
         * moving target still redraws as often as the slower clock allows rather than also waiting to get further away.
         */
        /// <summary>
        /// How much longer than the refresh rate says the field waits between rebuilds. One is the refresh rate as set.
        /// </summary>
        public float RebuildScale => _rebuildScale;

        internal void SetRebuildScale(float value) => _rebuildScale = math.max(value, 1f);

        /*
         * Resolved every time rather than cached, so a target that is swapped, resized or knocked over is described
         * correctly without anything having to announce it. The component lookup is cached against the transform it
         * was found on, since GetComponent every rebuild on a target that never changes is a call for nothing.
         *
         * A target with no HordeTarget on it is a point, which is what every target was before shapes existed.
         */
        /// <summary>
        /// Where the goal is and how much ground it covers in grid space, which is a bare point unless the target has a HordeTarget.
        /// </summary>
        public HordeGoalArea GoalArea
        {
            get
            {
                if (!target) return default;

                if (_shapeSource != target)
                {
                    _shapeSource = target;
                    _shape = target.GetComponent<HordeTarget>();
                }

                HordeGoalArea area = _shape ? _shape.Area : HordeGoalArea.Point(target.position);
                area.Centre = Plane.ToGrid(area.Centre);

                return area;
            }
        }

        /*
         * Queued rather than applied on the spot, because the walkability array is being read by the expansion for
         * as long as one is in flight, and on a large grid that is most of every interval. Applied at the top of
         * the next frame that has no expansion running, which is a handful of frames at worst.
         *
         * Bodies stop walking into it sooner than that. The movement job tests walkability on every step it takes,
         * so the moment the cells go the crowd stops entering them, and only the routing waits for the next
         * expansion to notice. In between, bodies aim through the new structure and are stopped at its edge, which
         * separation then spreads out around it.
         */
        /// <summary>
        /// Takes the ground under an area out of the grid, so the crowd routes around whatever was built there.
        /// </summary>
        /// <param name="area">The world area the structure covers.</param>
        /// <param name="updateRouting">Whether the field is expanded again so the crowd routes around it, rather than only walking into it and sliding past.</param>
        /// <param name="kind">Whether the ground is taken away or merely shut, so a crowd still routes to a gate.</param>
        /*
         * The kind comes before the routing flag, and is worth the break to callers it causes. It used to trail
         * both defaults, which made it the easiest argument in the pair to leave off, and leaving it off on the
         * release half of a gate silently decrements the solid count instead: the gate is never given back and the
         * cells stay shut for good, with nothing in the field or the gizmos showing why.
         */
        public void BlockArea(Bounds area, HordeBlockKind kind = HordeBlockKind.SOLID, bool updateRouting = true) =>
            _blocks.Add(new HordeBlockRequest { Area = Plane.ToGrid(area), Delta = 1, UpdateRouting = updateRouting, Kind = kind });

        /// <summary>
        /// Gives back ground taken by a matching BlockArea, if the bake found it walkable to begin with.
        /// </summary>
        /// <param name="area">The same world area that was blocked.</param>
        /// <param name="updateRouting">Whether the field is expanded again for it.</param>
        /// <param name="kind">The same kind it was blocked with, or the counts will not come back to zero and the ground never reopens.</param>
        public void UnblockArea(Bounds area, HordeBlockKind kind = HordeBlockKind.SOLID, bool updateRouting = true) =>
            _blocks.Add(new HordeBlockRequest { Area = Plane.ToGrid(area), Delta = -1, UpdateRouting = updateRouting, Kind = kind });

        /// <summary>
        /// How many block or unblock requests have been queued and not yet applied, which is normally zero.
        /// </summary>
        public int PendingBlocks => _blocks.Count;

        /// <summary>
        /// The area the grid covers right now, in world space.
        /// </summary>
        public Bounds GridBounds
        {
            get
            {
                if (!_field.IsBaked) return default;

                HordeGridInfo grid = _field.Grid;
                Vector3 size = new Vector3(grid.Width * grid.CellSize, 0f, grid.Height * grid.CellSize);

                return Plane.ToWorld(new Bounds((Vector3)grid.Origin + new Vector3(size.x * .5f, 0f, size.z * .5f), size));
            }
        }

        /// <summary>
        /// The middle of the grid in world space.
        /// </summary>
        public Vector3 GridCentre => GridBounds.center;

        /// <summary>
        /// Whether cells that came into view when the grid last moved are still being sampled, so the new ground is not there yet.
        /// </summary>
        public bool IsSamplingGrid => _field.HasUnsampled;

        /// <summary>
        /// Whether a world position is inside the grid.
        /// </summary>
        /// <param name="position">World position.</param>
        /// <returns>True when the grid has a cell there.</returns>
        public bool IsInsideGrid(Vector3 position) => _field.IsBaked && _field.Grid.IndexOf(Plane.ToGrid(position)) >= 0;

        /*
         * Snapped to whole cells of the grid as it was baked, so a cell always covers the same patch of ground however
         * often it moves. On a tile map that keeps every cell lined up with the tiles under it.
         */
        /// <summary>
        /// Moves the grid so it is centred as near as whole cells allow on a world position. Nothing moves it otherwise.
        /// </summary>
        /// <param name="centre">Where the middle of the grid should be, in world space.</param>
        /// <returns>How many cells it moved along each ground axis, which is zero when it was already there.</returns>
        public Vector2Int MoveGrid(Vector3 centre)
        {
            if (!_field.IsBaked) return Vector2Int.zero;

            HordeGridInfo grid = _field.Grid;
            float2 wanted = ((float3)Plane.ToGrid(centre)).xz - new float2(grid.Width, grid.Height) * grid.CellSize * .5f;
            int2 offset = (int2)math.round((wanted - grid.Origin.xz) / grid.CellSize);

            ShiftGrid(new Vector2Int(offset.x, offset.y));

            return new Vector2Int(offset.x, offset.y);
        }

        /*
         * Everything already inside the grid is kept, so the crowd keeps its routes, obstacles stay blocked and congestion
         * stays on the ground it was measured on. Only the strip that came into view is new, and it is sampled over the next
         * frames, cellsSampledPerFrame at a time. Bodies that end up outside the grid are handled by HordeFlowMovement's
         * Outside Grid setting.
         *
         * The crowd's jobs are finished first, because they read the grid and are about to have it changed under them.
         */
        /// <summary>
        /// Moves the grid by whole cells. Nothing moves it otherwise.
        /// </summary>
        /// <param name="cells">Cells to move by. In 2D x is world X and y is world Y. In 3D x is world X and y is world Z.</param>
        public void ShiftGrid(Vector2Int cells)
        {
            if (!_field.IsBaked || cells == Vector2Int.zero) return;

            int2 offset = new int2(cells.x, cells.y);
            HordeGridInfo before = _field.Grid;

            ApplyPendingBlocks();

            HordeFlowMovement movement = HordeFlowMovement.Instance;

            if (movement) movement.CompletePending();

            _field.Shift(offset);

            if (movement && movement.Driver == this) movement.OnGridShifted(before, offset);

            LayBlocksOnNewCells(before, offset);

            _sampler = CreateWalkabilitySource();
            _sampler.Begin(_field.Grid);
            _dirty = true;

            GridMoved?.Invoke(this, Plane.ToWorld(new float3(offset.x * before.CellSize, 0f, offset.y * before.CellSize)));
        }

        /*
         * Split into two rectangles that do not overlap, the columns that came in and then the rows that came in beside
         * them, so a corner covered by both is counted once.
         */
        private void LayBlocksOnNewCells(HordeGridInfo grid, int2 offset)
        {
            if (_activeBlocks.Count == 0) return;

            int2 last = new int2(grid.Width - 1, grid.Height - 1);
            int2 columnsMin = int2.zero;
            int2 columnsMax = new int2(-1, last.y);
            int2 rowsMin = int2.zero;
            int2 rowsMax = new int2(last.x, -1);

            if (offset.x > 0) columnsMin.x = math.max(grid.Width - offset.x, 0);
            if (offset.x != 0) columnsMax.x = offset.x > 0 ? last.x : math.min(-offset.x, grid.Width) - 1;

            if (offset.y > 0) rowsMin.y = math.max(grid.Height - offset.y, 0);
            if (offset.y != 0) rowsMax.y = offset.y > 0 ? last.y : math.min(-offset.y, grid.Height) - 1;

            // The rows leave out the columns already done.
            if (offset.x > 0) rowsMax.x = columnsMin.x - 1;
            else if (offset.x < 0) rowsMin.x = columnsMax.x + 1;

            for (int i = 0; i < _activeBlocks.Count; i++)
            {
                HordeBlockRequest block = _activeBlocks[i];

                if (columnsMax.x >= columnsMin.x) _field.ApplyBlock(block.Area, obstacleClearance, 1, block.Kind, columnsMin, columnsMax);
                if (rowsMax.y >= rowsMin.y && rowsMax.x >= rowsMin.x) _field.ApplyBlock(block.Area, obstacleClearance, 1, block.Kind, rowsMin, rowsMax);
            }
        }

        private void SampleNewCells()
        {
            if (!_field.HasUnsampled) return;

            // The expansion reads ground heights straight from the grid, and sampling writes them.
            TryPromoteBuild(true);

            if (_sampler == null)
            {
                _sampler = CreateWalkabilitySource();
                _sampler.Begin(_field.Grid);
            }

            if (!_field.SampleSome(_sampler, cellsSampledPerFrame, edgeClearance)) return;

            _sampler = null;
            _dirty = true;
        }

        private void Remember(HordeBlockRequest request)
        {
            if (request.Delta > 0)
            {
                _activeBlocks.Add(request);
                return;
            }

            for (int i = 0; i < _activeBlocks.Count; i++)
            {
                if (_activeBlocks[i].Kind != request.Kind || _activeBlocks[i].Area != request.Area) continue;

                _activeBlocks.RemoveAt(i);
                return;
            }
        }

        private void ApplyPendingBlocks()
        {
            if (_blocks.Count == 0) return;

            bool changed = false;

            /*
             * Nothing is applied before there is a grid to apply it to, and nothing is thrown away for having
             * arrived early either. A structure enabled in a scene that bakes on start would otherwise be queued,
             * found unapplicable, and cleared along with the rest, leaving an obstacle that looks configured and
             * blocks nothing for the rest of the session.
             */
            if (!_field.IsBaked) return;

            /*
             * No longer waits for a frame with no expansion running. It used to, because the expansion reads the
             * walkability it was editing, and on a grid large enough that an expansion outlasts the interval that
             * asks for one there is no such frame: a building switched off never came back, for good. The
             * expansion takes its own copy of what it reads now, so this can write whenever it likes.
             */

            for (int i = 0; i < _blocks.Count; i++)
            {
                HordeBlockRequest request = _blocks[i];

                WarnIfGroundWasNeverThere(request);
                Remember(request);

                if (!_field.ApplyBlock(request.Area, obstacleClearance, request.Delta, request.Kind)) continue;

                /*
                 * Only the requests that asked for it. A batch holding one static building and twenty carts has to
                 * expand for the building, and would otherwise expand for the carts as well and give back exactly
                 * what leaving them out of the routing was for.
                 */
                changed |= request.UpdateRouting;
            }

            _blocks.Clear();

            if (changed) _dirty = true;
        }

        /*
         * The one failure in this system that looks exactly like a bug in it. A structure standing on ground the
         * bake never found blocks nothing, because there is nothing there to take, and switching it off gives
         * nothing back, because there is nothing to give. What is seen is a crowd walking around a building that
         * has been removed, and every part of the routing that produced it was correct.
         *
         * Almost always the building was in the scene when the navmesh was baked, so Unity carved a hole under it
         * and this grid copied the hole. A structure meant to be taken away at runtime has to be left out of the
         * navmesh bake and blocked here instead, so that the ground under it exists to be given back.
         *
         * Editor and development builds only, since it is a scene setup mistake rather than anything a player can
         * cause, and it is checked on the way in rather than every frame.
         */
        [Conditional("UNITY_EDITOR"), Conditional("DEVELOPMENT_BUILD")]
        private void WarnIfGroundWasNeverThere(HordeBlockRequest request)
        {
            if (request.Delta <= 0 || request.Kind != HordeBlockKind.SOLID) return;
            if (_field.HasBakedGround(request.Area, obstacleClearance)) return;

            /*
             * The same mistake has a different cause in 2D. There is no navmesh to carve, but a collider on a blocking
             * layer is a wall as far as the bake is concerned, so an obstacle that is also on one was baked as wall.
             */
            string cause = !WalksNavMesh
                ? "The usual cause is that its Collider2D is on one of the driver's Blocking Layers, so the bake already treated it as wall. "
                    + "Put runtime obstacles on a layer the driver does not block on and let this block them instead."
                : space == HordeSpace.WORLD_2D
                    ? "The usual cause is that it has a NavMeshModifier set to Not Walkable, so NavMeshPlus carved a hole under it when baking. "
                        + "Tick Ignore From Build on that modifier, rebake, and let this block it instead."
                    : "The usual cause is that it was present when the NavMesh was baked, which carved a hole under it. "
                        + "Exclude it from the NavMesh bake and let this block it instead.";

            Debug.LogWarning($"[MiHordeTraffic] A solid obstacle at {(Vector3)Plane.ToWorld(request.Area.center)} covers no ground the bake found walkable, "
                + $"so it blocks nothing and switching it off will not open a path. {cause}", this);
        }

        /*
         * Promoted when it happens to be finished rather than waited for. The main thread's share of an expansion
         * is now the swap at the end of it, whatever the grid costs to expand.
         */
        private void TryPromoteBuild(bool wait = false)
        {
            if (!_field.HasPendingBuild) return;

            if (wait) _field.Complete();
            else if (!_field.TryComplete()) return;

            _totalMilliseconds += (Stopwatch.GetTimestamp() - _buildStart) * 1000d / Stopwatch.Frequency;
            _builds++;
        }

        /*
         * Public so the path scheduler can own the timing when the flow field is the technique under test. A
         * rebuild that happens in the driver's own LateUpdate is real work the harness cannot see, and a technique
         * whose only cost is invisible would measure as free, which is the one result this whole comparison exists
         * to avoid.
         */
        /// <summary>
        /// Advances the rebuild countdown and expands the field if it came due.
        /// </summary>
        /// <param name="deltaTime">Time since the last call.</param>
        /// <returns>True when the field was rebuilt this call.</returns>
        public bool Rebuild(float deltaTime)
        {
            TryPromoteBuild();
            ApplyPendingBlocks();

            if (!target || !_field.IsBaked) return false;

            _countdown -= deltaTime;
            _sinceRebuild += deltaTime;

            float3 goal = Plane.ToGrid(target.position);

            /*
             * Either the ceiling has come round, or the goal has moved far enough to be worth redrawing for and
             * enough time has passed since the last expansion to afford one.
             */
            /*
             * Dirty counts as due, rather than waiting for the ceiling to come round. Ground appearing or going
             * away is a change somebody made, usually while watching, and holding the answer back for the rest of
             * an interval reads as the switch not having worked. It also matters when the expansion is refused
             * below for one already being in flight: without this the retry waits out another whole interval
             * instead of coming back next frame, and on a grid where expansions outlast the interval that is a
             * change that lands late every single time.
             */
            bool due = _countdown <= 0f || _dirty;
            bool moved = _hasLastGoal
                && _sinceRebuild >= minimumRebuildInterval * _rebuildScale
                && math.distancesq(goal.xz, _lastGoal.xz) >= rebuildDistance * rebuildDistance;

            if (!due && !moved) return false;

            /*
             * The interval is a ceiling on how stale the field may be, not an instruction to recompute it. An
             * expansion from an unmoved goal across unchanged costs produces the field that is already there, cell
             * for cell, so running one is work with no result. On a static target with congestion off that is every
             * rebuild the driver would ever do, which on a large grid is the whole cost of the system spent on
             * arriving back where it started.
             *
             * Any movement counts here rather than the rebuild distance, because the distance test above is about
             * redrawing early and this is about whether there is anything to redraw at all. The epsilon is there so
             * a target parented to something that jitters in the last decimal place does not read as movement.
             */
            if (!_dirty
                && !_costsChanged
                && _field.IsBuilt
                && _hasLastGoal
                && math.distancesq(goal.xz, _lastGoal.xz) <= STATIONARY_EPSILON_SQUARED)
            {
                _countdown = rebuildInterval * _rebuildScale;
                return false;
            }

            _countdown = rebuildInterval * _rebuildScale;
            _sinceRebuild = 0f;
            _lastGoal = goal;
            _hasLastGoal = true;

            if (!_field.Schedule(GoalArea, directionMode, 8, maximumSlope, gatePenalty)) return false;

            _dirty = false;
            _costsChanged = false;
            _buildStart = Stopwatch.GetTimestamp();

            return true;
        }

    }
}
