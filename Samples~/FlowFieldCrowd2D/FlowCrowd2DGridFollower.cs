using MiHordeTraffic.Pathing.FlowField;
using UnityEngine;

namespace MiHordeTraffic.Samples.FlowFieldCrowd2D
{
    /*
     * The package never moves the grid on its own, because only the game knows when that makes sense: following the
     * player, switching to another area, or never. This is the simplest version of following, for a map bigger than any
     * grid worth paying for. The grid is sized to a bit more than the screen and moves once the followed object is a set
     * distance from its middle, not every frame, so the cost of sampling new ground is paid now and then rather than
     * constantly.
     *
     * Turn Fit To Level off on the driver and set its Bounds to the grid size wanted, centred on where play starts.
     */
    /// <summary>
    /// Moves the flow field grid to stay centred on an object, such as the player, whenever it strays far enough from the middle.
    /// </summary>
    public class FlowCrowd2DGridFollower : MonoBehaviour
    {

        [Tooltip("The driver whose grid moves. Left empty it uses the one in the scene.")]
        [SerializeField] private HordeFlowFieldDriver driver;

        [Tooltip("What the grid stays centred on. Left empty it follows the driver's target.")]
        [SerializeField] private Transform follow;

        [Tooltip("How far the followed object may get from the middle of the grid, as a share of the grid's size, before the grid moves.")]
        [SerializeField, Range(.05f, .45f)] private float recentreAt = .2f;

        [Tooltip("Draw the area the grid covers in the Scene view while playing.")]
        [SerializeField] private bool drawGrid = true;

        // In Start rather than OnEnable, since the driver only says it is the one in the scene once its own Awake has run.
        private void Start()
        {
            driver = driver ? driver : HordeFlowFieldDriver.Instance;

            if (driver) driver.GridMoved += OnGridMoved;
        }

        private void OnDestroy()
        {
            if (driver) driver.GridMoved -= OnGridMoved;
        }

        private void LateUpdate()
        {
            Transform followed = follow ? follow : driver ? driver.Target : null;

            if (!followed || !driver || !driver.Field.IsBaked) return;

            Bounds grid = driver.GridBounds;
            Vector3 away = followed.position - grid.center;

            bool farX = Mathf.Abs(away.x) > grid.size.x * recentreAt;
            bool farY = Mathf.Abs(away.y) > grid.size.y * recentreAt;

            if (farX || farY) driver.MoveGrid(followed.position);
        }

        private void OnGridMoved(HordeFlowFieldDriver moved, Vector3 offset) => Debug.Log($"[FlowCrowd2DGridFollower] Grid moved by {offset}, now centred on {moved.GridCentre}.", this);

        private void OnDrawGizmos()
        {
            if (!drawGrid || !driver || !driver.Field.IsBaked) return;

            Bounds grid = driver.GridBounds;

            Gizmos.color = driver.IsSamplingGrid ? Color.yellow : Color.cyan;
            Gizmos.DrawWireCube(grid.center, grid.size);
        }

    }
}
