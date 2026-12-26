using System.Diagnostics;
using MiHordeTraffic.Pathing.FlowField;
using Unity.Mathematics;
using UnityEngine;

namespace MiHordeTraffic.Detail
{
    /*
     * Off unless it is in the scene, and the package behaves exactly as it did before when it is not. Disabling the component
     * switches everything it does off again, the area and the levels together.
     *
     * Bodies inside the area are updated every frame exactly as before. Bodies outside it are moved and separated every few
     * frames, spread evenly so no frame carries all of them, and each one moves the whole time it waited, so it walks at its real
     * speed. The margin is there so the change is never on screen: a body walking in is at full rate on the frame it crosses into
     * the area, and its first step may be a few frames long.
     *
     * Ordered before the mover and separation, so both read this frame's area. The path scheduler runs earlier still and reads
     * the rebuild scale a frame late, which is a quarter of a second's interval being decided one frame after the level changed.
     */
    /// <summary>
    /// Updates bodies outside the area that matters less often, and lowers detail one step at a time when the PC cannot hold its frame rate.
    /// </summary>
    [DefaultExecutionOrder(-150)]
    [DisallowMultipleComponent]
    public class HordeDetail : MonoBehaviour
    {

        private static readonly FrameTiming[] TIMINGS = new FrameTiming[1];

        private static HordeDetail _instance;
        private static long _mainThreadTicks;

        [Header("Area")]
        [Tooltip("Update bodies outside the area less often. Off updates every body every frame, and only the levels below do anything.")]
        [SerializeField] private bool thinOutside = true;
        [Tooltip("Where the area comes from. CAMERA follows what the camera shows on the ground every frame. BOUNDS is a box the game sets.")]
        [SerializeField] private HordeDetailArea area = HordeDetailArea.CAMERA;
        [Tooltip("The camera whose view is the area. Empty uses the main camera.")]
        [SerializeField] private Camera areaCamera;
        [Tooltip("The area in world space, for BOUNDS.")]
        [SerializeField] private Bounds areaBounds = new Bounds(Vector3.zero, new Vector3(20f, 20f, 20f));
        [Tooltip("World units added around the area on every side. A body coming in is at full rate from here, so make it wider than a body walks in a few frames.")]
        [SerializeField, Min(0f)] private float margin = 3f;
        [Tooltip("Every how many frames bodies outside the area are moved and separated.")]
        [SerializeField, Range(2, 16)] private int outsideInterval = 4;

        [Header("Adjust To The PC")]
        [Tooltip("Lower detail one step at a time while the PC cannot hold the target frame rate, and try going back up after a while.")]
        [SerializeField] private bool adaptive = false;
        [Tooltip("The frame rate to hold. Zero uses Application.targetFrameRate, or 60 when that is not set.")]
        [SerializeField, Min(0)] private int targetFrameRate = 0;
        [Tooltip("The smallest part of the frame the horde has to take on the main thread before lowering detail can help. Below it the slowdown is somewhere else.")]
        [SerializeField, Range(0f, 1f)] private float minimumShare = .1f;
        [Tooltip("The level used while Adaptive is off, and the one it starts from.")]
        [SerializeField, Range(0, HordeDetailLevels.MAXIMUM)] private int level = 0;

        private readonly HordeDetailGovernor _governor = new HordeDetailGovernor();

        private HordeDetailRates _movementRates = HordeDetailRates.FULL;
        private HordeDetailRates _separationRates = HordeDetailRates.FULL;

        /// <summary>
        /// The HordeDetail in the loaded scene, or null when there is none.
        /// </summary>
        public static HordeDetail Instance => _instance;

        /// <summary>
        /// The detail level in use, from zero for the settings as given up to HordeDetailLevels.MAXIMUM.
        /// </summary>
        public int Level => level;

        /// <summary>
        /// Whether the level follows the frame rate on its own.
        /// </summary>
        public bool Adaptive => adaptive;

        /// <summary>
        /// The frame rate the adaptive level tries to hold.
        /// </summary>
        public float TargetFrameRate => targetFrameRate > 0 ? targetFrameRate : Application.targetFrameRate > 0 ? Application.targetFrameRate : 60f;

        /// <summary>
        /// The smoothed frame time the adaptive level is judging, in milliseconds.
        /// </summary>
        public float FrameMilliseconds => _governor.FrameMilliseconds;

        /// <summary>
        /// The smoothed time the horde spends on the main thread each frame, in milliseconds.
        /// </summary>
        public float HordeMilliseconds => _governor.HordeMilliseconds;

        /// <summary>
        /// Whether bodies outside an area are being updated less often this frame.
        /// </summary>
        public bool HasArea => _movementRates.HasArea;

        /// <summary>
        /// Every how many frames bodies outside the area are updated at the current level.
        /// </summary>
        public int OutsideInterval => HordeDetailLevels.OutsideInterval(level, outsideInterval);

        internal static HordeDetailRates MovementRates => _instance ? _instance._movementRates : HordeDetailRates.FULL;

        internal static HordeDetailRates SeparationRates => _instance ? _instance._separationRates : HordeDetailRates.FULL;

        /// <summary>
        /// Sets the level by hand, which also switches Adaptive off so it stays where it was put.
        /// </summary>
        /// <param name="value">From zero to HordeDetailLevels.MAXIMUM.</param>
        public void SetLevel(int value)
        {
            adaptive = false;
            level = math.clamp(value, 0, HordeDetailLevels.MAXIMUM);
            _governor.Reset(level);
        }

        /// <summary>
        /// Switches the adaptive level on or off. It carries on from the level in use.
        /// </summary>
        /// <param name="value">True to follow the frame rate.</param>
        public void SetAdaptive(bool value)
        {
            if (adaptive == value) return;

            adaptive = value;
            _governor.Reset(level);
        }

        /// <summary>
        /// Changes the frame rate the adaptive level tries to hold.
        /// </summary>
        /// <param name="value">Frames per second, or zero for Application.targetFrameRate.</param>
        public void SetTargetFrameRate(int value) => targetFrameRate = math.max(value, 0);

        /// <summary>
        /// Switches thinning out bodies outside the area on or off.
        /// </summary>
        /// <param name="value">True to update bodies outside the area less often.</param>
        public void SetThinOutside(bool value) => thinOutside = value;

        /// <summary>
        /// Uses a camera's view as the area.
        /// </summary>
        /// <param name="value">The camera, or null for the main camera.</param>
        public void SetCamera(Camera value)
        {
            areaCamera = value;
            area = HordeDetailArea.CAMERA;
        }

        /// <summary>
        /// Uses a box as the area. Call it again whenever the box moves.
        /// </summary>
        /// <param name="value">The area in world space, before the margin.</param>
        public void SetArea(Bounds value)
        {
            areaBounds = value;
            area = HordeDetailArea.BOUNDS;
        }

        /// <summary>
        /// Changes the margin around the area.
        /// </summary>
        /// <param name="value">World units on every side.</param>
        public void SetMargin(float value) => margin = math.max(value, 0f);

        /// <summary>
        /// Whether a world position is inside the area, margin included, as of this frame.
        /// </summary>
        /// <param name="world">The position to test.</param>
        /// <returns>True inside, and always true when there is no area.</returns>
        public bool Contains(Vector3 world)
        {
            if (!_movementRates.HasArea) return true;

            float2 ground = HordePlane.Active.Ground(world);

            return math.all(ground >= _movementRates.AreaMin) && math.all(ground <= _movementRates.AreaMax);
        }

        /*
         * Called by the mover and separation with the timestamp they started at. It is what tells a slow frame that the horde is
         * part of the reason apart from one where it is not, and it is a timestamp rather than a profiler marker because markers
         * are not there in a release build.
         */
        internal static void AddMainThreadTime(long startTicks)
        {
            if (_instance) _mainThreadTicks += Stopwatch.GetTimestamp() - startTicks;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            _instance = null;
            _mainThreadTicks = 0;
        }

        private void Awake()
        {
            if (_instance && _instance != this)
            {
                UnityEngine.Debug.LogWarning("[MiHordeTraffic] More than one HordeDetail in the scene. Only the first is used.", this);
                return;
            }

            _instance = this;
            _governor.Reset(level);
        }

        private void OnEnable()
        {
            if (!_instance) _instance = this;
        }

        private void OnDisable()
        {
            _movementRates = HordeDetailRates.FULL;
            _separationRates = HordeDetailRates.FULL;

            HordeFlowFieldDriver driver = HordeFlowFieldDriver.Instance;

            if (driver) driver.SetRebuildScale(1f);
        }

        private void OnDestroy()
        {
            if (_instance == this) _instance = null;
        }

        private void Update()
        {
            if (_instance != this) return;

            Govern();

            float2 areaMin = float2.zero;
            float2 areaMax = float2.zero;
            bool hasArea = thinOutside && TryResolveArea(out areaMin, out areaMax);

            _movementRates = new HordeDetailRates
            {
                HasArea = hasArea,
                AreaMin = areaMin,
                AreaMax = areaMax,
                InsideInterval = 1,
                OutsideInterval = HordeDetailLevels.OutsideInterval(level, outsideInterval)
            };

            _separationRates = _movementRates;
            _separationRates.InsideInterval = HordeDetailLevels.InsideSeparationInterval(level);

            HordeFlowFieldDriver driver = HordeFlowFieldDriver.Instance;

            if (driver) driver.SetRebuildScale(HordeDetailLevels.RebuildScale(level));
        }

        /*
         * The horde time handed in is last frame's, since this runs before the mover and separation have done this frame's work.
         * Frame Timing Stats are read when the project has them on, and only to tell a frame held up by the graphics card apart.
         */
        private void Govern()
        {
            float hordeMs = (float)(_mainThreadTicks * 1000d / Stopwatch.Frequency);

            _mainThreadTicks = 0;

            if (!adaptive) return;

            if (_governor.Tick(Time.unscaledDeltaTime, hordeMs, IsGpuBound(), TargetFrameRate, minimumShare, _movementRates.HasArea))
                level = _governor.Level;
        }

        private static bool IsGpuBound()
        {
            if (!FrameTimingManager.IsFeatureEnabled()) return false;

            FrameTimingManager.CaptureFrameTimings();

            if (FrameTimingManager.GetLatestTimings(1, TIMINGS) == 0) return false;

            FrameTiming timing = TIMINGS[0];
            double cpu = timing.cpuMainThreadFrameTime - timing.cpuMainThreadPresentWaitTime;

            return timing.gpuFrameTime > 0d && timing.gpuFrameTime > cpu * 1.1d;
        }

        /*
         * The camera's corners are cast onto the ground and boxed. For a top down orthographic camera that is exactly its view,
         * and for a tilted perspective one it is the patch of ground the view covers, out to the far plane where a corner looks
         * above the horizon. The ground is level with the target, or at zero without one.
         */
        private bool TryResolveArea(out float2 areaMin, out float2 areaMax)
        {
            HordePlane plane = HordePlane.Active;

            areaMin = float2.zero;
            areaMax = float2.zero;

            if (area == HordeDetailArea.BOUNDS)
            {
                areaMin = plane.Ground(areaBounds.min) - margin;
                areaMax = plane.Ground(areaBounds.max) + margin;
                return true;
            }

            Camera view = areaCamera ? areaCamera : Camera.main;

            if (!view) return false;

            HordeFlowFieldDriver driver = HordeFlowFieldDriver.Instance;
            Vector3 normal = plane.Is2D ? Vector3.forward : Vector3.up;
            Vector3 groundPoint = driver && driver.Target ? driver.Target.position : Vector3.zero;
            Plane ground = new Plane(normal, groundPoint);

            areaMin = new float2(float.MaxValue);
            areaMax = new float2(float.MinValue);

            for (int corner = 0; corner < 4; corner++)
            {
                Ray ray = view.ViewportPointToRay(new Vector3(corner & 1, corner >> 1, 0f));
                Vector3 hit = ground.Raycast(ray, out float distance) && distance <= view.farClipPlane ? ray.GetPoint(distance) : ray.GetPoint(view.farClipPlane);
                float2 point = plane.Ground(hit);

                areaMin = math.min(areaMin, point);
                areaMax = math.max(areaMax, point);
            }

            areaMin -= margin;
            areaMax += margin;
            return true;
        }

        private void OnValidate()
        {
            level = math.clamp(level, 0, HordeDetailLevels.MAXIMUM);

            if (Application.isPlaying && !adaptive) _governor.Reset(level);
        }

        private void OnDrawGizmosSelected()
        {
            if (!Application.isPlaying || !_movementRates.HasArea) return;

            HordePlane plane = HordePlane.Active;
            float2 centre = (_movementRates.AreaMin + _movementRates.AreaMax) * .5f;
            float2 size = _movementRates.AreaMax - _movementRates.AreaMin;

            Gizmos.color = Color.cyan;
            Gizmos.matrix = plane.GizmoMatrix;
            Gizmos.DrawWireCube(new Vector3(centre.x, 0f, centre.y), new Vector3(size.x, 0f, size.y));
            Gizmos.matrix = Matrix4x4.identity;
        }

    }
}
