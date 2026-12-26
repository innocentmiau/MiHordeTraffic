namespace MiHordeTraffic.Detail
{
    /*
     * Ordered by what a player can see. Bodies outside the area are off screen, so thinning them out further costs nothing
     * visible. The field rebuilding less often is next: the crowd reacts to the target a little later, but every body still
     * moves smoothly. Separation inside the area comes last, and even then movement stays every frame and the push carries
     * over between solves, so bodies on screen never jump, they only sort themselves out a little more slowly.
     */
    /// <summary>
    /// What each detail level changes, from zero, which is the settings as given, to the most saved.
    /// </summary>
    public static class HordeDetailLevels
    {

        /// <summary>
        /// The highest level there is.
        /// </summary>
        public const int MAXIMUM = 5;

        private const int OUTSIDE_LEVEL = 1;

        /// <summary>
        /// Every how many frames bodies outside the area are updated at a level.
        /// </summary>
        /// <param name="level">The detail level.</param>
        /// <param name="interval">The interval set on HordeDetail, used as it is at level zero.</param>
        /// <returns>The interval in frames.</returns>
        public static int OutsideInterval(int level, int interval) => level >= OUTSIDE_LEVEL ? interval * 2 : interval;

        /// <summary>
        /// How much longer than the refresh rate says the field waits between rebuilds at a level.
        /// </summary>
        /// <param name="level">The detail level.</param>
        /// <returns>One at the refresh rate as set, more for longer waits.</returns>
        public static float RebuildScale(int level) => level >= 3 ? 3f : level >= 2 ? 2f : 1f;

        /// <summary>
        /// Every how many frames separation solves bodies inside the area at a level. Movement inside the area is always every frame.
        /// </summary>
        /// <param name="level">The detail level.</param>
        /// <returns>The interval in frames.</returns>
        public static int InsideSeparationInterval(int level) => level >= 5 ? 3 : level >= 4 ? 2 : 1;

        /*
         * The outside step does nothing when nothing is outside, so with no area it is passed over rather than spent: going down
         * would otherwise wait a whole cooldown on a level that cannot help, and going up would try one that cannot fail.
         */
        /// <summary>
        /// The level one step down in detail from another.
        /// </summary>
        /// <param name="level">The current level.</param>
        /// <param name="hasArea">Whether bodies outside an area are being thinned out at all.</param>
        /// <returns>The next level, never above the maximum.</returns>
        public static int Lower(int level, bool hasArea)
        {
            int next = level + 1;

            if (next == OUTSIDE_LEVEL && !hasArea) next++;

            return next > MAXIMUM ? MAXIMUM : next;
        }

        /// <summary>
        /// The level one step up in detail from another.
        /// </summary>
        /// <param name="level">The current level.</param>
        /// <param name="hasArea">Whether bodies outside an area are being thinned out at all.</param>
        /// <returns>The previous level, never below zero.</returns>
        public static int Raise(int level, bool hasArea)
        {
            int next = level - 1;

            if (next == OUTSIDE_LEVEL && !hasArea) next--;

            return next < 0 ? 0 : next;
        }

    }
}
