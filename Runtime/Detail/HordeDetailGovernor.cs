using Unity.Mathematics;

namespace MiHordeTraffic.Detail
{
    /*
     * Watches the frame time and moves the detail level one step at a time. Kept apart from the component so the rules can be
     * read in one place, with no Unity calls in them.
     *
     * Going down needs the average over about a second to stay too slow for a while, so one slow frame, a garbage collection or a
     * level loading, moves nothing. After a step it waits for the average to catch up before judging again.
     *
     * Going up cannot be judged from the frame time. With vSync or a frame limit a PC that holds sixty frames shows sixteen and a
     * bit milliseconds whether it had room to spare or none at all. So after holding the target for a while it tries the next
     * level up and watches. If the frame rate drops it goes straight back down, and waits twice as long before the next try, so a
     * PC that is just at the edge does not swap levels every few seconds.
     *
     * It does not go down when the horde is a small part of the frame, which is what a slow graphics card or a heavy scene
     * looks like from here: thinning out the crowd would cost detail and buy nothing.
     */
    /// <summary>
    /// Decides the detail level from the frame time, the horde's share of it and whether the graphics card is the limit.
    /// </summary>
    internal class HordeDetailGovernor
    {

        // How quickly the averages follow the frame time, in seconds. About a second to settle.
        private const float SMOOTHING_SECONDS = .5f;

        // Frames longer than this are a hitch, such as loading, not a sign of anything, and are left out.
        private const float HITCH_SECONDS = .25f;

        // How far above the target frame time counts as not holding it, and how close counts as holding it.
        private const float SLOW_MARGIN = 1.08f;
        private const float HOLDING_MARGIN = 1.03f;

        private const float DOWN_DELAY = 1.5f;
        private const float COOLDOWN = 2f;
        private const float TRIAL_SECONDS = 2.5f;
        private const float FIRST_UP_WAIT = 5f;
        private const float LONGEST_UP_WAIT = 60f;

        private float _frameMs;
        private float _hordeMs;
        private bool _gpuBound;
        private float _slowFor;
        private float _holdingFor;
        private float _sinceChange;
        private float _upWait = FIRST_UP_WAIT;
        private bool _trying;
        private float _tryingFor;

        /// <summary>
        /// The level decided so far.
        /// </summary>
        public int Level { get; private set; }

        /// <summary>
        /// The smoothed frame time in milliseconds.
        /// </summary>
        public float FrameMilliseconds => _frameMs;

        /// <summary>
        /// The smoothed time the horde spent on the main thread each frame, in milliseconds.
        /// </summary>
        public float HordeMilliseconds => _hordeMs;

        /// <summary>
        /// Seconds the governor will hold the target before trying the next level up.
        /// </summary>
        public float UpWait => _upWait;

        /// <summary>
        /// Starts again from a level, as though it had just been reached.
        /// </summary>
        /// <param name="level">The level to start from.</param>
        public void Reset(int level)
        {
            Level = math.clamp(level, 0, HordeDetailLevels.MAXIMUM);
            _slowFor = 0f;
            _holdingFor = 0f;
            _sinceChange = 0f;
            _trying = false;
            _tryingFor = 0f;
            _upWait = FIRST_UP_WAIT;
        }

        /// <summary>
        /// Feeds one frame and moves the level if the rules say so.
        /// </summary>
        /// <param name="frameSeconds">How long the frame took, unscaled.</param>
        /// <param name="hordeMilliseconds">How long the horde spent on the main thread in it.</param>
        /// <param name="gpuBound">Whether the graphics card is the slower side, when that is known.</param>
        /// <param name="targetFrameRate">The frame rate to hold.</param>
        /// <param name="minimumShare">The smallest part of the frame the horde has to be before going down can help.</param>
        /// <param name="hasArea">Whether bodies outside an area are being thinned out.</param>
        /// <returns>True when the level changed.</returns>
        public bool Tick(float frameSeconds, float hordeMilliseconds, bool gpuBound, float targetFrameRate, float minimumShare, bool hasArea)
        {
            if (frameSeconds <= 0f || frameSeconds > HITCH_SECONDS || targetFrameRate <= 0f) return false;

            float blend = math.saturate(frameSeconds / SMOOTHING_SECONDS);

            _frameMs = _frameMs <= 0f ? frameSeconds * 1000f : math.lerp(_frameMs, frameSeconds * 1000f, blend);
            _hordeMs = math.lerp(_hordeMs, hordeMilliseconds, blend);
            _gpuBound = gpuBound;
            _sinceChange += frameSeconds;

            float budget = 1000f / targetFrameRate;
            bool slow = _frameMs > budget * SLOW_MARGIN;
            bool holding = _frameMs <= budget * HOLDING_MARGIN;

            if (_trying) return Judge(frameSeconds, slow, hasArea);

            _slowFor = slow ? _slowFor + frameSeconds : 0f;
            _holdingFor = holding ? _holdingFor + frameSeconds : 0f;

            bool helps = !_gpuBound && _hordeMs >= _frameMs * minimumShare;

            if (slow && helps && _slowFor >= DOWN_DELAY && _sinceChange >= COOLDOWN && Level < HordeDetailLevels.MAXIMUM)
            {
                Change(HordeDetailLevels.Lower(Level, hasArea));
                return true;
            }

            if (Level > 0 && _holdingFor >= _upWait && _sinceChange >= COOLDOWN)
            {
                Change(HordeDetailLevels.Raise(Level, hasArea));
                _trying = true;
                _tryingFor = 0f;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Watches a level that was just tried, and goes back down if it does not hold.
        /// </summary>
        private bool Judge(float frameSeconds, bool slow, bool hasArea)
        {
            _tryingFor += frameSeconds;

            if (slow)
            {
                _trying = false;
                _upWait = math.min(_upWait * 2f, LONGEST_UP_WAIT);
                Change(HordeDetailLevels.Lower(Level, hasArea));
                return true;
            }

            if (_tryingFor < TRIAL_SECONDS) return false;

            _trying = false;
            _upWait = FIRST_UP_WAIT;
            return false;
        }

        private void Change(int level)
        {
            Level = level;
            _slowFor = 0f;
            _holdingFor = 0f;
            _sinceChange = 0f;
        }

    }
}
