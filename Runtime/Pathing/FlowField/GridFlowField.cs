using System;
using System.Collections.Generic;
using MiHordeTraffic.Jobs;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

namespace MiHordeTraffic.Pathing.FlowField
{
    /*
     * Owns the grid, the buffers and the schedule. The bake is separate from the expansion and runs once, because
     * asking the engine about a cell, through the navmesh or through 2D physics, is a call out to native per cell and
     * doing that per rebuild would cost far more than the routing it serves.
     * The expansion afterwards touches no engine API at all, which is the whole reason for baking rather than querying as we go.
     *
     * Cost starts at one everywhere and is the hook congestion writes into. Nothing else about the expansion has
     * to know congestion exists.
     */
    /// <summary>
    /// A flow field over a baked walkability grid, expanded outward from a goal so every cell knows which way to walk.
    /// </summary>
    public class GridFlowField : IDisposable
    {

        private static readonly ProfilerMarker BAKE_MARKER = new ProfilerMarker("MiHordeTraffic.Pathing.Bake");
        private static readonly ProfilerMarker BUILD_MARKER = new ProfilerMarker("MiHordeTraffic.Pathing.FlowField");

        private NativeArray<byte> _walkable;

        /*
         * What the bake decided, kept apart from what the jobs read, so a structure put down at runtime can be
         * taken away again exactly. Blocking is an overlay on top of the bake rather than an edit of it: without
         * the original there is no way to know whether a cell freed by demolishing a wall was ever walkable in the
         * first place, and guessing turns every removed building into a hole in the map.
         *
         * A count rather than a flag, because footprints overlap. Two structures sharing a cell, or one landing
         * inside another's clearance margin, both have to be gone before the ground comes back.
         */
        private NativeArray<byte> _walkableBaked;
        private NativeArray<int> _blocked;

        /*
         * Cells that are shut rather than gone. They stay walkable, so the expansion routes through them and every
         * cell behind one keeps a real cost to reach the goal, and the mover refuses to step into them, so nobody
         * actually passes. That pair is the whole trick: the field leads a crowd to the door and the door holds it.
         *
         * Kept apart from the blocked count because they are opposite answers. Blocking takes ground away and
         * nothing should ever route at it; gating leaves the ground and makes it expensive, which is the only way
         * to say closed to something that only understands distance.
         */
        private NativeArray<int> _gated;
        private NativeArray<float> _cost;
        private NativeArray<float> _integration;
        private NativeArray<float> _height;
        private NativeArray<float> _density;
        private NativeList<GridFlowFieldBuildJob.HeapEntry> _heap;
        private NativeArray<int> _goalIndex;

        /*
         * The expansion writes into these and they are swapped with the live pair once it finishes, which is what
         * lets it run for as many frames as it needs.
         *
         * Joining on the spot was fine while a grid was small enough for the whole expansion to fit inside a frame,
         * and stops being fine the moment it is not: a million cell grid is most of a fifth of a second, and paying
         * that on the main thread is a hitch every rebuild interval. Leaving it in flight instead means the bodies
         * need something consistent to read in the meantime, and the only thing that is is the field as it was
         * before. Writing into the live arrays across a frame boundary would have a crowd steering off an
         * expansion that has reached half of the map.
         *
         * Cost is copied rather than shared, for the same reason from the other side. Congestion rewrites it every
         * frame from the mover, so an expansion still reading it two frames later would be reading a buffer being
         * changed underneath it. The copy is one memcpy at schedule time against a race that is otherwise real.
         */
        private NativeArray<float> _integrationBack;
        private NativeArray<float> _costSnapshot;

        /*
         * Copied for the expansion for the same reason the cost is, and it took a worse failure to notice. The
         * expansion reads walkability and gates for as long as it is in flight, so a structure going up or coming
         * down could not edit them and had to wait for a frame with nothing running. On a grid where an expansion
         * finishes inside the rebuild interval that is a wait of a few frames. On one where it does not, there is
         * no such frame ever, and an obstacle switched off simply never came back.
         */
        private NativeArray<byte> _walkableSnapshot;
        private NativeArray<int> _gatedSnapshot;

        /*
         * What the walkability source said about each cell, before the edge clearance was taken off. A moved grid needs it:
         * the cells along the old edge were eroded as though the world stopped there, and once new ground arrives beside
         * them they have to be worked out again from what was really sampled, not from what the erosion left.
         */
        private NativeArray<byte> _sampled;

        /*
         * Cells that came into view when the grid moved and have not been asked about yet. They count as no ground
         * until their whole batch is done, so ground appears in one piece rather than in rows as it is sampled.
         */
        private NativeArray<byte> _unsampled;
        private readonly List<int> _toSample = new List<int>();
        private int _toSampleNext;
        private int2 _sampledMin;
        private int2 _sampledMax;


#if UNITY_EDITOR
        /*
         * Baking is on a context menu, which means it can be run in edit mode, which means these buffers can exist
         * without any MonoBehaviour lifetime around them: nothing is ever destroyed in edit mode, so OnDestroy
         * never comes and the memory survives until the domain reloads and the collections detector reports it as
         * a leak with no stack to point at.
         *
         * Held in a list rather than found through the driver, because in edit mode the driver's Awake has not run
         * and its static instance is null, so there is nothing to ask. Anything that has allocated puts itself
         * here and is released before the reload, whoever owns it.
         */
        private static readonly List<GridFlowField> LIVE = new List<GridFlowField>();

        [UnityEditor.InitializeOnLoadMethod]
        private static void ReleaseBeforeAssemblyReload() =>
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                for (int i = LIVE.Count - 1; i >= 0; i--)
                    LIVE[i].Dispose();

                LIVE.Clear();
            };
#endif

        private JobHandle _handle;
        private bool _scheduled;

        /// <summary>
        /// The shape of the grid.
        /// </summary>
        public HordeGridInfo Grid { get; private set; }

        /// <summary>
        /// The plane this field was baked for, which is how world positions handed to it are turned into cells.
        /// </summary>
        public HordePlane Plane { get; private set; }

        /// <summary>
        /// Whether a bake has produced a usable grid.
        /// </summary>
        public bool IsBaked => _walkable.IsCreated;

        /// <summary>
        /// Whether the last expansion reached anything.
        /// </summary>
        public bool IsBuilt { get; private set; }

        /// <summary>
        /// How many cells the bake found walkable.
        /// </summary>
        public int WalkableCells { get; private set; }

        /// <summary>
        /// What fraction of the grid is walkable. A low number means the bounds are much larger than the floor,
        /// and every cell outside it is memory and expansion checks spent on ground that does not exist.
        /// </summary>
        public float WalkableFraction => IsBaked && Grid.Count > 0 ? (float)WalkableCells / Grid.Count : 0f;

        /// <summary>
        /// Per cell traversal multipliers, which congestion weighting writes into. One means normal speed.
        /// </summary>
        public NativeArray<float> Cost => _cost;

        /// <summary>
        /// How a cell's direction is taken from the integration field, as of the last expansion.
        /// </summary>
        public FlowDirectionMode DirectionMode { get; private set; } = FlowDirectionMode.GRADIENT;

        /// <summary>
        /// Smoothed count of bodies standing in each cell, which is what bodies slow down for.
        /// </summary>
        public NativeArray<float> Density => _density;

        /// <summary>
        /// Per cell walkability, as sampled at bake time and with solid runtime obstacles taken out of it.
        /// </summary>
        public NativeArray<byte> Walkable => _walkable;

        /// <summary>
        /// How many gates cover each cell. Above zero the cell routes but cannot be walked into.
        /// </summary>
        public NativeArray<int> Gated => _gated;

        /// <summary>
        /// Per cell navmesh height, for putting bodies on the ground without asking the navmesh again.
        /// </summary>
        public NativeArray<float> Height => _height;

        /// <summary>
        /// Per cell cost to reach the goal, or float.MaxValue where the goal cannot be reached.
        /// </summary>
        public NativeArray<float> Integration => _integration;

        /// <summary>
        /// Asks a walkability source about every cell once to decide what is walkable. Main thread, and not cheap, so call it
        /// when the map changes rather than when the crowd does.
        /// </summary>
        /// <param name="bounds">Area to cover, in grid space with the ground on XZ.</param>
        /// <param name="cellSize">Width of one cell.</param>
        /// <param name="source">What decides whether a cell is ground, such as the navmesh or 2D colliders.</param>
        /// <param name="edgeClearance">How far from unwalkable ground a cell must be to count as walkable.</param>
        /// <param name="plane">The plane the scene is on, kept so the queries that take a world position can convert it.</param>
        public void Bake(Bounds bounds, float cellSize, IHordeWalkabilitySource source, float edgeClearance, HordePlane plane = default)
        {
            Dispose();

            Plane = plane;

            HordeGridInfo grid = new HordeGridInfo
            {
                /*
                 * Y is the plane the bake samples from and the height gizmos draw at, not the floor of the bounds
                 * volume. Cell maths only ever uses XZ, so putting the sample height here costs nothing and stops
                 * everything without a navmesh hit being drawn metres below the ground it is describing.
                 */
                Origin = new float3(bounds.min.x, bounds.center.y, bounds.min.z),
                CellSize = math.max(cellSize, .01f),
                Width = math.max(1, (int)math.ceil(bounds.size.x / math.max(cellSize, .01f))),
                Height = math.max(1, (int)math.ceil(bounds.size.z / math.max(cellSize, .01f)))
            };

            Grid = grid;

            int count = grid.Count;

            _walkable = new NativeArray<byte>(count, Allocator.Persistent);
            _walkableBaked = new NativeArray<byte>(count, Allocator.Persistent);
            _blocked = new NativeArray<int>(count, Allocator.Persistent);
            _gated = new NativeArray<int>(count, Allocator.Persistent);
            _cost = new NativeArray<float>(count, Allocator.Persistent);
            _costSnapshot = new NativeArray<float>(count, Allocator.Persistent);
            _walkableSnapshot = new NativeArray<byte>(count, Allocator.Persistent);
            _gatedSnapshot = new NativeArray<int>(count, Allocator.Persistent);
            _integration = new NativeArray<float>(count, Allocator.Persistent);
            _integrationBack = new NativeArray<float>(count, Allocator.Persistent);
            _height = new NativeArray<float>(count, Allocator.Persistent);
            _density = new NativeArray<float>(count, Allocator.Persistent);
            _sampled = new NativeArray<byte>(count, Allocator.Persistent);
            _unsampled = new NativeArray<byte>(count, Allocator.Persistent);
            _toSample.Clear();
            _toSampleNext = 0;
            _heap = new NativeList<GridFlowFieldBuildJob.HeapEntry>(math.max(count / 4, 64), Allocator.Persistent);
            _goalIndex = new NativeArray<int>(1, Allocator.Persistent);

#if UNITY_EDITOR
            if (!LIVE.Contains(this)) LIVE.Add(this);
#endif

            int walkable = 0;

            using (BAKE_MARKER.Auto())
            {
                source.Begin(grid);

                for (int i = 0; i < count; i++)
                {
                    _cost[i] = 1f;

                    if (!source.Sample(grid.CentreOf(grid.CellAt(i)), out float height)) continue;

                    _walkable[i] = 1;
                    _height[i] = height;
                    walkable++;
                }
            }

            NativeArray<byte>.Copy(_walkable, _sampled, count);

            if (edgeClearance > 0f) walkable = Erode(edgeClearance);

            /*
             * Taken after the erosion, so the record of what the bake produced is the same thing the jobs were
             * about to read. Blocking is layered on this, never on the pre erosion answer.
             */
            NativeArray<byte>.Copy(_walkable, _walkableBaked, count);

            WalkableCells = walkable;
        }

        /*
         * Pulls the walkable area in from its edges, so a body is not asked to walk along ground where only its
         * centre fits. Unity's navmesh is already inset by the agent radius, but the radius it was baked for is
         * whatever the agent type says rather than how wide the model actually is, and a body half a metre across
         * standing exactly on the last legal centimetre still looks like it is falling off.
         *
         * Measured as a distance rather than counted in cells, so the inset means the same thing whatever the grid
         * resolution is. Read from a copy, because eroding in place would let a cell removed early in the sweep
         * remove its neighbours later in the same pass and eat inwards without stopping.
         */
        private int Erode(float clearance)
        {
            NativeArray<byte> source = new NativeArray<byte>(_walkable, Allocator.Temp);

            /*
             * The half cell is part of the reach because the gap below is measured to the near edge of a cell
             * rather than to its centre, so ground within the clearance can sit a cell further out than dividing
             * alone suggests.
             */
            int reach = (int)math.ceil(clearance / Grid.CellSize + .5f);
            float clearanceSquared = clearance * clearance;
            int walkable = 0;

            for (int i = 0; i < source.Length; i++)
            {
                if (source[i] == 0) continue;

                bool keep = IsClearOfEdges(source, Grid.CellAt(i), reach, clearanceSquared);

                if (keep) walkable++;
                else _walkable[i] = 0;
            }

            source.Dispose();

            return walkable;
        }

        private bool IsClearOfEdges(NativeArray<byte> source, int2 cell, int reach, float clearanceSquared)
        {
            bool keep = true;

            for (int z = -reach; z <= reach && keep; z++)
            for (int x = -reach; x <= reach && keep; x++)
            {
                int2 neighbour = cell + new int2(x, z);

                bool blocked = !Grid.Contains(neighbour) || source[Grid.IndexOf(neighbour)] == 0;
                if (!blocked) continue;

                /*
                 * Measured to the near edge of the unwalkable cell rather than to its centre, because what a
                 * body wants clearance from is where the ground stops, and that is half a cell nearer than the
                 * middle of the cell describing it.
                 *
                 * Centre to centre overstated every gap by that half cell, and at the default settings it
                 * overstated it past the setting itself: a metre of cells with half a metre of clearance
                 * compared one against a half and eroded nothing at all, so the field silently did nothing for
                 * anyone who had not raised it above their cell size.
                 */
                float2 gap = math.max(math.abs(new float2(x, z)) - .5f, 0f) * Grid.CellSize;

                if (math.lengthsq(gap) <= clearanceSquared) keep = false;
            }

            return keep;
        }

        /// <summary>
        /// Schedules an expansion from a goal, if one is not already in flight.
        /// </summary>
        /// <param name="goal">Where the crowd is heading.</param>
        /// <param name="mode">How the cost field is turned into a direction.</param>
        /// <param name="goalSearchRadius">How many cells out to look for walkable ground when the goal is not on any.</param>
        /// <returns>True when an expansion was scheduled.</returns>
        public bool Schedule(HordeGoalArea area, FlowDirectionMode mode = FlowDirectionMode.GRADIENT, int goalSearchRadius = 8, float maximumSlope = 0f, float gatePenalty = 100f)
        {
            if (_scheduled || !IsBaked) return false;

            DirectionMode = mode;

            NativeArray<float>.Copy(_cost, _costSnapshot, _cost.Length);
            NativeArray<byte>.Copy(_walkable, _walkableSnapshot, _walkable.Length);
            NativeArray<int>.Copy(_gated, _gatedSnapshot, _gated.Length);

            JobHandle build = new GridFlowFieldBuildJob
            {
                Grid = Grid,
                Walkable = _walkableSnapshot,
                Cost = _costSnapshot,
                Height = _height,
                Gated = _gatedSnapshot,
                GatePenalty = math.max(gatePenalty, 1f),
                MaximumSlope = maximumSlope,
                Integration = _integrationBack,
                Heap = _heap,
                GoalIndex = _goalIndex,
                Area = area,
                GoalSearchRadius = math.max(0, goalSearchRadius)
            }
            .Schedule();

            /*
             * The expansion is the whole of the work now. Turning the result into a direction per cell used to be a
             * second job over the entire grid, and it was the thing occupying every worker for the frames after a
             * rebuild: nothing waited on it, but with the pool full the mover's own chain had nobody to run it.
             * A direction is a local slope of what this job produces, so it is taken where it is asked for instead.
             */
            _handle = build;

            _scheduled = true;
            JobHandle.ScheduleBatchedJobs();
            return true;
        }

        /// <summary>
        /// Whether an expansion is in flight, so nothing else may be scheduled and its result is not readable yet.
        /// </summary>
        public bool HasPendingBuild => _scheduled;


        /*
         * Asked rather than waited on, which is the whole difference between a grid that can be a kilometre across
         * and one that cannot. Nothing needs this expansion to land on any particular frame: the rebuild interval
         * already says the field is allowed to be a quarter of a second out of date, and an expansion that takes
         * three frames is inside that budget while a main thread that waits three frames for it is not.
         */
        /// <summary>
        /// Promotes an expansion that has already finished on its own, without ever waiting for one that has not.
        /// </summary>
        /// <returns>True when an expansion was promoted this call.</returns>
        public bool TryComplete()
        {
            if (!_scheduled || !_handle.IsCompleted) return false;

            Complete();
            return true;
        }

        /// <summary>
        /// Joins an outstanding expansion, if there is one, waiting for it if it has not finished.
        /// </summary>
        public void Complete()
        {
            if (!_scheduled) return;

            using (BUILD_MARKER.Auto())
                _handle.Complete();

            _scheduled = false;

            /*
             * Swapped rather than copied. What the jobs wrote becomes what everything reads from this moment on,
             * and what everything was reading becomes the scratch the next expansion writes into.
             */
            (_integration, _integrationBack) = (_integrationBack, _integration);

            IsBuilt = _goalIndex[0] >= 0;
        }

        /*
         * Applied to the cells a structure covers rather than by re-sampling the navmesh, because the footprint is
         * already known exactly and re-baking is a call out to native per cell across the whole grid. On a
         * kilometre of map that is most of half a second to describe a two metre building.
         *
         * Nothing here touches the navmesh, and under flow movement nothing needs it to: the mover reads this grid
         * and only this grid. A project that also runs NavMeshAgent movement has to keep the navmesh in step
         * itself, which is what the async surface rebuild is for.
         *
         * The clearance is added to the footprint rather than re-running the erosion pass. Around a solid rectangle
         * those are the same answer, and one is a loop over a handful of cells while the other is a loop over the
         * map.
         */
        /// <summary>
        /// Blocks or unblocks the cells an area covers, as an overlay on what the bake found.
        /// </summary>
        /// <param name="area">World area the structure covers.</param>
        /// <param name="clearance">Extra margin to block around it, matching the bake's edge clearance.</param>
        /// <param name="delta">One to block, minus one to unblock.</param>
        /// <param name="kind">Whether the ground is taken away or merely shut.</param>
        /// <returns>True when the grid changed and the field needs expanding again.</returns>
        public bool ApplyBlock(Bounds area, float clearance, int delta, HordeBlockKind kind = HordeBlockKind.SOLID) =>
            ApplyBlock(area, clearance, delta, kind, int2.zero, new int2(Grid.Width - 1, Grid.Height - 1));

        /// <summary>
        /// Blocks or unblocks the cells an area covers, touching only the cells inside a rectangle of the grid.
        /// </summary>
        /// <param name="area">World area the structure covers, in grid space.</param>
        /// <param name="clearance">Extra margin to block around it.</param>
        /// <param name="delta">One to block, minus one to unblock.</param>
        /// <param name="kind">Whether the ground is taken away or merely shut.</param>
        /// <param name="limitMin">Lowest cell that may be changed.</param>
        /// <param name="limitMax">Highest cell that may be changed.</param>
        /// <returns>True when the grid changed and the field needs expanding again.</returns>
        public bool ApplyBlock(Bounds area, float clearance, int delta, HordeBlockKind kind, int2 limitMin, int2 limitMax)
        {
            if (!IsBaked || delta == 0) return false;

            float margin = math.max(clearance, 0f);

            int2 min = Grid.CellOf(new float3(area.min.x - margin, 0f, area.min.z - margin));
            int2 max = Grid.CellOf(new float3(area.max.x + margin, 0f, area.max.z + margin));

            min = math.max(min, math.max(limitMin, int2.zero));
            max = math.min(max, math.min(limitMax, new int2(Grid.Width - 1, Grid.Height - 1)));

            if (math.any(min > max)) return false;

            bool changed = false;

            for (int z = min.y; z <= max.y; z++)
            for (int x = min.x; x <= max.x; x++)
            {
                int index = Grid.IndexOf(new int2(x, z));

                if (kind == HordeBlockKind.GATE)
                {
                    /*
                     * Walkability is left alone on purpose. A gate that took the ground away would be a wall, and
                     * the expansion would stop reaching past it, which is the behaviour this exists to replace.
                     */
                    _gated[index] = math.max(_gated[index] + delta, 0);
                    changed = true;
                    continue;
                }

                _blocked[index] = math.max(_blocked[index] + delta, 0);

                byte was = _walkable[index];
                byte now = (byte)(_walkableBaked[index] != 0 && _blocked[index] == 0 ? 1 : 0);

                if (was == now) continue;

                _walkable[index] = now;
                WalkableCells += now != 0 ? 1 : -1;
                changed = true;
            }

            return changed;
        }

        /// <summary>
        /// Whether cells that came into view when the grid moved are still waiting to be sampled.
        /// </summary>
        public bool HasUnsampled => _toSampleNext < _toSample.Count;

        /// <summary>
        /// How many cells that came into view when the grid moved are still waiting to be sampled.
        /// </summary>
        public int UnsampledCells => _toSample.Count - _toSampleNext;

        /*
         * Everything still inside the grid keeps what it knew: its ground, the obstacles on it, its congestion and its
         * route to the goal. That is what lets a crowd carry on walking through a move without a pause. Only the strip
         * that came into view starts empty, as no ground and no route, and is sampled afterwards by SampleSome.
         *
         * An expansion still in flight is waited for first. It was expanding the grid as it was, and its answer has to
         * be slid over with everything else rather than land afterwards describing ground the grid has left.
         */
        /// <summary>
        /// Moves the grid by whole cells, keeping everything known about the cells that are still inside it.
        /// </summary>
        /// <param name="offset">Cells to move by, positive towards larger grid x and z.</param>
        public void Shift(int2 offset)
        {
            if (!IsBaked || offset.Equals(int2.zero)) return;

            Complete();

            int width = Grid.Width;
            int height = Grid.Height;

            HordeGridShift.Shift(_walkable, width, height, offset, (byte)0);
            HordeGridShift.Shift(_walkableBaked, width, height, offset, (byte)0);
            HordeGridShift.Shift(_sampled, width, height, offset, (byte)0);
            HordeGridShift.Shift(_unsampled, width, height, offset, (byte)1);
            HordeGridShift.Shift(_blocked, width, height, offset, 0);
            HordeGridShift.Shift(_gated, width, height, offset, 0);
            HordeGridShift.Shift(_cost, width, height, offset, 1f);
            HordeGridShift.Shift(_integration, width, height, offset, float.MaxValue);
            HordeGridShift.Shift(_height, width, height, offset, Grid.Origin.y);
            HordeGridShift.Shift(_density, width, height, offset, 0f);

            HordeGridInfo grid = Grid;

            grid.Origin += new float3(offset.x * grid.CellSize, 0f, offset.y * grid.CellSize);
            Grid = grid;

            // Gathered again from scratch, because a second move before the first strip was done renumbers every cell in it.
            _toSample.Clear();
            _toSampleNext = 0;
            _sampledMin = new int2(width, height);
            _sampledMax = new int2(-1, -1);

            for (int i = 0; i < _unsampled.Length; i++)
            {
                if (_unsampled[i] == 0) continue;

                int2 cell = grid.CellAt(i);

                _toSample.Add(i);
                _sampledMin = math.min(_sampledMin, cell);
                _sampledMax = math.max(_sampledMax, cell);
            }

            CountWalkable();
        }

        /// <summary>
        /// Asks the walkability source about some of the cells that came into view, and lays the ground once all of them are done.
        /// </summary>
        /// <param name="source">What decides whether a cell is ground, already begun for this grid.</param>
        /// <param name="budget">Most cells to sample in this call, or zero for all of them.</param>
        /// <param name="edgeClearance">The same edge clearance the bake used.</param>
        /// <returns>True when this call finished the batch and the new ground is in place.</returns>
        public bool SampleSome(IHordeWalkabilitySource source, int budget, float edgeClearance)
        {
            if (!HasUnsampled) return false;

            int end = budget > 0 ? math.min(_toSample.Count, _toSampleNext + budget) : _toSample.Count;

            using (BAKE_MARKER.Auto())
            {
                for (int k = _toSampleNext; k < end; k++)
                {
                    int index = _toSample[k];
                    bool ground = source.Sample(Grid.CentreOf(Grid.CellAt(index)), out float height);

                    _unsampled[index] = 0;
                    _sampled[index] = (byte)(ground ? 1 : 0);

                    if (ground) _height[index] = height;
                }
            }

            _toSampleNext = end;

            if (HasUnsampled) return false;

            RefreshGround(_sampledMin, _sampledMax, edgeClearance);

            /*
             * The bake treats the edge of the grid as a wall, so cells along it lose their clearance. After a move a
             * different set of cells is on the edge, and the ones the grid kept were worked out when they were further in.
             */
            if (edgeClearance > 0f)
            {
                int reach = (int)math.ceil(edgeClearance / Grid.CellSize + .5f);
                int2 last = new int2(Grid.Width - 1, Grid.Height - 1);

                RefreshGround(int2.zero, new int2(last.x, reach - 1), edgeClearance, false);
                RefreshGround(new int2(0, last.y - reach + 1), last, edgeClearance, false);
                RefreshGround(int2.zero, new int2(reach - 1, last.y), edgeClearance, false);
                RefreshGround(new int2(last.x - reach + 1, 0), last, edgeClearance, false);
            }

            CountWalkable();

            _toSample.Clear();
            _toSampleNext = 0;

            return true;
        }

        /*
         * Worked out again for the new strip and for a band beside it as wide as the clearance reaches, because the cells
         * along the old edge were eroded as though the world ended there.
         */
        private void RefreshGround(int2 min, int2 max, float clearance, bool widen = true)
        {
            int reach = clearance > 0f ? (int)math.ceil(clearance / Grid.CellSize + .5f) : 0;
            float clearanceSquared = clearance * clearance;
            int grow = widen ? reach : 0;

            min = math.max(min - grow, int2.zero);
            max = math.min(max + grow, new int2(Grid.Width - 1, Grid.Height - 1));

            for (int z = min.y; z <= max.y; z++)
            for (int x = min.x; x <= max.x; x++)
            {
                int2 cell = new int2(x, z);
                int index = Grid.IndexOf(cell);
                bool ground = _sampled[index] != 0 && (reach == 0 || IsClearOfEdges(_sampled, cell, reach, clearanceSquared));

                _walkableBaked[index] = (byte)(ground ? 1 : 0);
                _walkable[index] = (byte)(ground && _blocked[index] == 0 ? 1 : 0);
            }
        }

        private void CountWalkable()
        {
            int walkable = 0;

            for (int i = 0; i < _walkable.Length; i++)
                if (_walkable[i] != 0) walkable++;

            WalkableCells = walkable;
        }

        /// <summary>
        /// Which way a body standing at a world position should walk.
        /// </summary>
        /// <param name="position">World position.</param>
        /// <param name="direction">Direction along the ground, world XZ in 3D and world XY in 2D, or zero when there is no route.</param>
        /// <returns>True when the position is on the grid and the goal is reachable from it.</returns>
        public bool TryGetFlow(float3 position, out float2 direction)
        {
            direction = float2.zero;

            if (!IsBuilt) return false;

            int index = Grid.IndexOf(Plane.ToGrid(position));
            if (index < 0 || _walkable[index] == 0) return false;

            direction = HordeFlowDirection.At(Grid, _walkable, _integration, index, DirectionMode);
            return !direction.Equals(float2.zero);
        }

        /// <summary>
        /// The navmesh height under a cell, for drawing and for placing bodies.
        /// </summary>
        /// <param name="index">Flat grid index.</param>
        /// <returns>World Y at that cell.</returns>
        public float HeightAt(int index) => _height[index];

        /// <summary>
        /// Whether a cell was found walkable at bake time.
        /// </summary>
        /// <param name="index">Flat grid index.</param>
        /// <returns>True when walkable.</returns>
        public bool IsWalkable(int index) => _walkable[index] != 0;

        /// <summary>
        /// Whether the bake found navmesh under a cell, ignoring anything blocking it since.
        /// </summary>
        /// <param name="index">Flat index of the cell.</param>
        /// <returns>True when the cell was walkable when the grid was baked.</returns>
        /*
         * The difference between this and IsWalkable is the difference between the two reasons a cell is shut, and
         * they need telling apart because only one of them can be reopened. Ground a runtime structure is standing
         * on comes back when it leaves. Ground the bake never found does not, whatever is switched off, because
         * there was never anything there to give back.
         *
         * That distinction is invisible in the field itself, where both are simply unwalkable, and mistaking the
         * second for the first looks exactly like an obstacle refusing to clear.
         */
        public bool IsBakedWalkable(int index) => _walkableBaked[index] != 0;

        /// <summary>
        /// How many runtime obstacles are currently holding a cell.
        /// </summary>
        /// <param name="index">Flat index of the cell.</param>
        /// <returns>The block count, which is zero when nothing is holding it.</returns>
        public int BlockCountAt(int index) => _blocked[index];

        /// <summary>
        /// How many gates are currently holding a cell shut, which is zero for ordinary walkable ground.
        /// </summary>
        /// <param name="index">Flat index of the cell.</param>
        /// <returns>The gate count, which is zero when the cell is open.</returns>
        public int GateCountAt(int index) => _gated[index];

        /// <summary>
        /// Whether the bake found any walkable ground under an area, which decides whether blocking it can be undone.
        /// </summary>
        /// <param name="area">World area to test.</param>
        /// <param name="clearance">Extra metres around it, matching what a block would use.</param>
        /// <returns>True when at least one covered cell was walkable at bake time.</returns>
        public bool HasBakedGround(Bounds area, float clearance)
        {
            if (!IsBaked) return false;

            float margin = math.max(clearance, 0f);

            int2 min = Grid.CellOf(new float3(area.min.x - margin, 0f, area.min.z - margin));
            int2 max = Grid.CellOf(new float3(area.max.x + margin, 0f, area.max.z + margin));

            min = math.max(min, int2.zero);
            max = math.min(max, new int2(Grid.Width - 1, Grid.Height - 1));

            for (int z = min.y; z <= max.y; z++)
            for (int x = min.x; x <= max.x; x++)
            {
                int index = Grid.IndexOf(new int2(x, z));

                // Ground still waiting to be sampled after a move may well be there, so it is not reported as missing.
                if (_walkableBaked[index] != 0 || _unsampled[index] != 0) return true;
            }

            return false;
        }

        /// <summary>
        /// Joins anything outstanding and frees every buffer.
        /// </summary>
        public void Dispose()
        {
            /*
             * Joining is allowed to fail without taking the buffers with it. Teardown order on quit is arbitrary,
             * and an exception out of Complete here would leave every array below still allocated and unowned.
             */
            if (_scheduled)
            {
                try
                {
                    _handle.Complete();
                }
                catch (System.Exception exception)
                {
                    Debug.LogException(exception);
                }

                _scheduled = false;
            }

            if (_walkable.IsCreated) _walkable.Dispose();
            if (_walkableBaked.IsCreated) _walkableBaked.Dispose();
            if (_blocked.IsCreated) _blocked.Dispose();
            if (_gated.IsCreated) _gated.Dispose();
            if (_cost.IsCreated) _cost.Dispose();
            if (_costSnapshot.IsCreated) _costSnapshot.Dispose();
            if (_walkableSnapshot.IsCreated) _walkableSnapshot.Dispose();
            if (_gatedSnapshot.IsCreated) _gatedSnapshot.Dispose();
            if (_integration.IsCreated) _integration.Dispose();
            if (_integrationBack.IsCreated) _integrationBack.Dispose();
            if (_height.IsCreated) _height.Dispose();
            if (_density.IsCreated) _density.Dispose();
            if (_sampled.IsCreated) _sampled.Dispose();
            if (_unsampled.IsCreated) _unsampled.Dispose();
            if (_heap.IsCreated) _heap.Dispose();
            if (_goalIndex.IsCreated) _goalIndex.Dispose();

            IsBuilt = false;
            WalkableCells = 0;
            _toSample.Clear();
            _toSampleNext = 0;

#if UNITY_EDITOR
            LIVE.Remove(this);
#endif
        }

    }
}
