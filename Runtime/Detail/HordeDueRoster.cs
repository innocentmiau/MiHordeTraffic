using MiHordeTraffic.Pathing.FlowField;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace MiHordeTraffic.Detail
{
    /*
     * One of these beside each roster that can thin its bodies out, the mover and every separation group. It keeps the per body
     * state the choice needs and is grown, filled and swapped by the roster that owns it, at the same points the roster changes
     * its own arrays, so a body that moves slot takes its phase and its waiting time with it.
     *
     * Phases are handed out in turn as bodies join, which spreads them evenly over the frames: with an interval of four, a
     * quarter of the bodies outside the area are due on each frame, rather than all of them every fourth frame.
     */
    /// <summary>
    /// The per body state for choosing which bodies of a roster are updated this frame, and the list of the ones that are.
    /// </summary>
    internal class HordeDueRoster
    {

        private const int MINIMUM_CAPACITY = 64;

        private static readonly ProfilerMarker DUE_MARKER = new ProfilerMarker("MiHordeTraffic.Detail.Due");

        private NativeArray<int> _phase;
        private NativeArray<float> _waited;
        private NativeArray<byte> _waitedTicks;
        private NativeArray<byte> _pending;
        private NativeArray<float> _elapsed;
        private NativeArray<byte> _elapsedTicks;
        private NativeList<int> _due;
        private int _capacity;
        private int _counter;
        private int _nextPhase;
        private bool _full = true;
        private bool _allDue = true;

        /// <summary>
        /// The time each body moves this update, or below zero for a body that is skipped.
        /// </summary>
        public NativeArray<float> Elapsed => _elapsed;

        /// <summary>
        /// How many updates each due body's time covers, counting this one.
        /// </summary>
        public NativeArray<byte> ElapsedTicks => _elapsedTicks;

        /// <summary>
        /// The slots of every body due this update, in slot order.
        /// </summary>
        public NativeList<int> Due => _due;

        /// <summary>
        /// Whether the last pick took every body, so nothing was skipped. The due list is not filled then, so walk the whole roster.
        /// </summary>
        public bool WasFull => _full;

        /*
         * True when the pick was not run at all, because every body is due and none has time to make up. That is every frame without
         * HordeDetail, and it is what keeps the package costing exactly what it did before for a project that never adds one: no job,
         * no list, and Elapsed is not written, so whoever reads it uses the frame's step for every body instead.
         */
        /// <summary>
        /// Whether every body moves exactly this update's step, in which case Elapsed was not written.
        /// </summary>
        public bool AllDue => _allDue;

        /// <summary>
        /// Makes room for a number of bodies, keeping what the first ones already hold. Only ever called with no job in flight.
        /// </summary>
        /// <param name="capacity">How many slots to have at least.</param>
        /// <param name="used">How many slots hold a body now.</param>
        public void EnsureCapacity(int capacity, int used)
        {
            if (capacity <= _capacity && _due.IsCreated) return;

            capacity = math.max(capacity, MINIMUM_CAPACITY);

            Grow(ref _phase, capacity, used);
            Grow(ref _waited, capacity, used);
            Grow(ref _waitedTicks, capacity, used);
            Grow(ref _pending, capacity, used);
            Grow(ref _elapsed, capacity, used);
            Grow(ref _elapsedTicks, capacity, used);

            if (!_due.IsCreated) _due = new NativeList<int>(capacity, Allocator.Persistent);

            _capacity = capacity;
        }

        /// <summary>
        /// Gives a newly added body its phase and makes it due on the next update.
        /// </summary>
        /// <param name="slot">The body's slot.</param>
        public void Add(int slot)
        {
            _phase[slot] = _nextPhase++ & int.MaxValue;
            _waited[slot] = 0f;
            _waitedTicks[slot] = 0;
            _pending[slot] = 1;
            _elapsed[slot] = -1f;
            _elapsedTicks[slot] = 0;
        }

        /// <summary>
        /// Moves a body's state from one slot to another, for the swap a removal does.
        /// </summary>
        /// <param name="from">The slot it was in.</param>
        /// <param name="to">The slot it is in now.</param>
        public void Move(int from, int to)
        {
            _phase[to] = _phase[from];
            _waited[to] = _waited[from];
            _waitedTicks[to] = _waitedTicks[from];
            _pending[to] = _pending[from];
            _elapsed[to] = _elapsed[from];
            _elapsedTicks[to] = _elapsedTicks[from];
        }

        /*
         * A teleported body starts again from where it landed, so the time it waited somewhere else is not walked from there.
         */
        /// <summary>
        /// Drops the time a body has waited and makes it due on the next update.
        /// </summary>
        /// <param name="slot">The body's slot.</param>
        public void Forget(int slot)
        {
            _waited[slot] = 0f;
            _waitedTicks[slot] = 0;
            _pending[slot] = 1;
        }

        /// <summary>
        /// Chooses the bodies due this update. Runs on the calling thread.
        /// </summary>
        /// <param name="positions">Where each body was last seen.</param>
        /// <param name="count">How many bodies the roster holds.</param>
        /// <param name="plane">The plane the scene works on.</param>
        /// <param name="gridSpace">True when the positions are in grid space rather than world space.</param>
        /// <param name="rates">How often bodies inside and outside the area are due.</param>
        /// <param name="step">The time this update covers.</param>
        public void Pick(NativeArray<float3> positions, int count, HordePlane plane, bool gridSpace, HordeDetailRates rates, float step)
        {
            /*
             * Run once more after thinning stops, so bodies that were waiting make up their time, and skipped from then on.
             */
            if (rates.IsFull && _full)
            {
                _allDue = true;
                _counter = (_counter + 1) & int.MaxValue;
                return;
            }

            _allDue = false;

            using (DUE_MARKER.Auto())
            {
                new HordeDueJob
                {
                    Plane = plane,
                    GridSpace = gridSpace,
                    Rates = rates,
                    Count = count,
                    Counter = _counter,
                    Step = step,
                    Positions = positions,
                    Phase = _phase,
                    Waited = _waited,
                    WaitedTicks = _waitedTicks,
                    Pending = _pending,
                    Elapsed = _elapsed,
                    ElapsedTicks = _elapsedTicks,
                    Due = _due
                }
                .Run();
            }

            _counter = (_counter + 1) & int.MaxValue;
            _full = _due.Length == count;
        }

        /// <summary>
        /// Frees every buffer. Only ever called with no job in flight.
        /// </summary>
        public void Dispose()
        {
            if (_phase.IsCreated) _phase.Dispose();
            if (_waited.IsCreated) _waited.Dispose();
            if (_waitedTicks.IsCreated) _waitedTicks.Dispose();
            if (_pending.IsCreated) _pending.Dispose();
            if (_elapsed.IsCreated) _elapsed.Dispose();
            if (_elapsedTicks.IsCreated) _elapsedTicks.Dispose();
            if (_due.IsCreated) _due.Dispose();

            _capacity = 0;
        }

        private static void Grow<T>(ref NativeArray<T> array, int capacity, int used) where T : struct
        {
            NativeArray<T> grown = new NativeArray<T>(capacity, Allocator.Persistent);

            if (array.IsCreated)
            {
                NativeArray<T>.Copy(array, grown, math.min(used, array.Length));
                array.Dispose();
            }

            array = grown;
        }

    }
}
