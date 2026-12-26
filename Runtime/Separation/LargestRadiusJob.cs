using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace MiHordeTraffic.Separation
{
    /*
     * Run on the main thread, inline, when HordeDetail is thinning bodies out. The radii of the bodies that are not due this tick
     * were copied over rather than read again, so the largest has to be found across the whole array, and keeping the old largest
     * instead meant it could only ever grow: one big body leaving the crowd kept the spatial hash at its size for good.
     */
    /// <summary>
    /// Finds the largest radius among a group's bodies.
    /// </summary>
    [BurstCompile(FloatPrecision.Low, FloatMode.Fast)]
    internal struct LargestRadiusJob : IJob
    {

        [ReadOnly] public NativeArray<float> Radii;

        public int Count;

        // One element, the largest radius.
        [WriteOnly] public NativeArray<float> Result;

        public void Execute()
        {
            float largest = 0f;

            for (int i = 0; i < Count; i++)
                largest = math.max(largest, Radii[i]);

            Result[0] = largest;
        }

    }
}
