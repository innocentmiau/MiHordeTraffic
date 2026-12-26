using Unity.Mathematics;

namespace MiHordeTraffic.Detail
{
    /*
     * Handed to each roster once a frame rather than read off the component body by body, so the mover and every separation
     * group decide from the same numbers and none of them reaches into a MonoBehaviour from a loop.
     */
    /// <summary>
    /// How often bodies inside and outside the area are updated this frame, and where the area is on the ground.
    /// </summary>
    internal struct HordeDetailRates
    {

        /// <summary>
        /// Every body every frame, which is how the package behaves without HordeDetail.
        /// </summary>
        public static readonly HordeDetailRates FULL = new HordeDetailRates { InsideInterval = 1, OutsideInterval = 1 };

        /// <summary>
        /// False when there is no area, in which case every body counts as inside it.
        /// </summary>
        public bool HasArea;

        /// <summary>
        /// The lowest corner of the area along the ground, which is world XZ in 3D and world XY in 2D.
        /// </summary>
        public float2 AreaMin;

        /// <summary>
        /// The highest corner of the area along the ground.
        /// </summary>
        public float2 AreaMax;

        /// <summary>
        /// Every how many updates a body inside the area is due. One is every update.
        /// </summary>
        public int InsideInterval;

        /// <summary>
        /// Every how many updates a body outside the area is due.
        /// </summary>
        public int OutsideInterval;

        /// <summary>
        /// Whether every body is due on every update, so nothing is being thinned out.
        /// </summary>
        public bool IsFull => InsideInterval <= 1 && (OutsideInterval <= 1 || !HasArea);

    }
}
