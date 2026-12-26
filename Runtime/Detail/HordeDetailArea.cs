namespace MiHordeTraffic.Detail
{
    /// <summary>
    /// Where HordeDetail takes the area that is updated every frame from.
    /// </summary>
    public enum HordeDetailArea
    {
        CAMERA, // what the camera shows on the ground, worked out again every frame, so a camera that jumps is followed at once
        BOUNDS // a box the game sets and moves itself
    }
}
