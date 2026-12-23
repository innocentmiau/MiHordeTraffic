namespace MiHordeTraffic.Movement
{
    /*
     * A body ends up outside the grid when a script moves the grid away from it, or when it spawns past the edge. The grid
     * knows nothing about the ground out there, so there is no route to follow, only the way back in.
     */
    /// <summary>
    /// What a body outside the flow field grid does to get back onto it.
    /// </summary>
    public enum HordeOutsideGrid
    {
        WALK_TO_GRID, // walks straight at the nearest edge of the grid, through walls, then finds walkable ground once inside
        TELEPORT_TO_GRID // is put on the nearest walkable cell with a route to the goal, as near the edge as it can find
    }
}
