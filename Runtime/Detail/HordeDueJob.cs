using MiHordeTraffic.Pathing.FlowField;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace MiHordeTraffic.Detail
{
    /*
     * Run on the main thread, inline, before anything loops over the roster. It is a few compares per body under Burst, and what
     * it hands back is a short list, so the managed loops after it walk only the bodies that are being updated instead of every
     * body to ask each one whether it is.
     *
     * Chosen by a phase each body was given when it joined, not by its slot. Slots are reused when a body is removed, so a body
     * picked by slot number could be picked twice in a row or passed over for good, depending on who left before it.
     *
     * Each body keeps the time it has waited, so when it is due it moves that whole time and walks at its real speed. A body
     * that comes into the area is due on that same update, which is why the area needs a margin: its first step can be a few
     * frames long, and the margin is what keeps that step out of sight.
     */
    /// <summary>
    /// Picks the bodies due this update and how much time each has to make up.
    /// </summary>
    [BurstCompile(FloatPrecision.Low, FloatMode.Fast)]
    internal struct HordeDueJob : IJob
    {

        public HordePlane Plane;

        // True for positions already in grid space, where the ground is XZ, false for world positions.
        public bool GridSpace;

        public HordeDetailRates Rates;

        public int Count;
        public int Counter;
        public float Step;

        [ReadOnly] public NativeArray<float3> Positions;
        [ReadOnly] public NativeArray<int> Phase;

        public NativeArray<float> Waited;
        public NativeArray<byte> WaitedTicks;
        public NativeArray<byte> Pending;

        // The time a due body moves this update, or below zero for a body that is skipped.
        [WriteOnly] public NativeArray<float> Elapsed;

        // How many updates a due body's time covers, counting this one.
        [WriteOnly] public NativeArray<byte> ElapsedTicks;

        public NativeList<int> Due;

        public void Execute()
        {
            Due.Clear();

            for (int i = 0; i < Count; i++)
            {
                if (IsDue(i))
                {
                    Elapsed[i] = Waited[i] + Step;
                    ElapsedTicks[i] = (byte)math.min(WaitedTicks[i] + 1, 255);
                    Waited[i] = 0f;
                    WaitedTicks[i] = 0;
                    Pending[i] = 0;
                    Due.Add(i);
                    continue;
                }

                Elapsed[i] = -1f;
                Waited[i] += Step;
                WaitedTicks[i] = (byte)math.min(WaitedTicks[i] + 1, 255);
            }
        }

        /*
         * Twice the interval is a safety net rather than the rule. When the level changes the interval with it, a body's phase can
         * land so that it would have to wait most of a new, longer cycle on top of what it already waited, and this caps that.
         */
        private bool IsDue(int index)
        {
            if (Pending[index] != 0) return true;

            int interval = Inside(index) ? Rates.InsideInterval : Rates.OutsideInterval;

            if (interval <= 1) return true;
            if (WaitedTicks[index] + 1 >= interval * 2) return true;

            return (uint)(Counter + Phase[index]) % (uint)interval == 0;
        }

        private bool Inside(int index)
        {
            if (!Rates.HasArea) return true;

            float3 position = Positions[index];
            float2 ground = GridSpace ? position.xz : Plane.Ground(position);

            return math.all(ground >= Rates.AreaMin) && math.all(ground <= Rates.AreaMax);
        }

    }
}
