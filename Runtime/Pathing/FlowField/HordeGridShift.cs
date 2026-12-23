using Unity.Collections;
using Unity.Mathematics;

namespace MiHordeTraffic.Pathing.FlowField
{
    /*
     * Moving the grid keeps every cell that is still inside it, so nothing has to be baked or expanded again for ground the
     * grid already knew. Each per cell array is slid over by whole rows, which is one memory copy a row rather than a
     * call per cell, and only the strip that came into view is filled in.
     */
    /// <summary>
    /// Slides per cell arrays over when the grid moves by whole cells, keeping what is still inside it.
    /// </summary>
    public static class HordeGridShift
    {

        /// <summary>
        /// Slides an array over so each cell keeps describing the same ground after the grid has moved.
        /// </summary>
        /// <param name="array">One value per cell, indexed z * width + x.</param>
        /// <param name="width">Cells across the grid.</param>
        /// <param name="height">Cells down the grid.</param>
        /// <param name="offset">How many cells the grid moved, positive towards larger x and z.</param>
        /// <param name="fill">What the cells that came into view start as.</param>
        public static void Shift<T>(NativeArray<T> array, int width, int height, int2 offset, T fill) where T : struct
        {
            if (!array.IsCreated || offset.Equals(int2.zero)) return;

            NativeArray<T> old = new NativeArray<T>(array, Allocator.Temp);

            int keptWidth = width - math.abs(offset.x);
            int from = math.max(offset.x, 0);
            int to = math.max(-offset.x, 0);

            for (int z = 0; z < height; z++)
            {
                int row = z * width;
                int source = z + offset.y;

                if (keptWidth <= 0 || source < 0 || source >= height)
                {
                    for (int x = 0; x < width; x++)
                        array[row + x] = fill;

                    continue;
                }

                NativeArray<T>.Copy(old, source * width + from, array, row + to, keptWidth);

                for (int x = 0; x < to; x++)
                    array[row + x] = fill;

                for (int x = to + keptWidth; x < width; x++)
                    array[row + x] = fill;
            }

            old.Dispose();
        }

        /// <summary>
        /// Whether a cell is one that came into view with the move, rather than one the grid already had.
        /// </summary>
        /// <param name="cell">The cell, after the move.</param>
        /// <param name="width">Cells across the grid.</param>
        /// <param name="height">Cells down the grid.</param>
        /// <param name="offset">How many cells the grid moved.</param>
        /// <returns>True for a cell with nothing known about it yet.</returns>
        public static bool IsNew(int2 cell, int width, int height, int2 offset)
        {
            int2 source = cell + offset;

            return source.x < 0 || source.y < 0 || source.x >= width || source.y >= height;
        }

        /// <summary>
        /// Moves a list of cell indices over with the grid, dropping the ones that left it.
        /// </summary>
        /// <param name="cells">Flat cell indices from before the move.</param>
        /// <param name="width">Cells across the grid.</param>
        /// <param name="height">Cells down the grid.</param>
        /// <param name="offset">How many cells the grid moved.</param>
        public static void Remap(NativeList<int> cells, int width, int height, int2 offset)
        {
            if (!cells.IsCreated) return;

            for (int i = cells.Length - 1; i >= 0; i--)
            {
                int2 cell = new int2(cells[i] % width, cells[i] / width) - offset;

                if (cell.x < 0 || cell.y < 0 || cell.x >= width || cell.y >= height) cells.RemoveAtSwapBack(i);
                else cells[i] = cell.y * width + cell.x;
            }
        }

    }
}
