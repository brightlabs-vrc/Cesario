using UdonSharp;
using UnityEngine;

namespace Cesario.Utilities
{
    /// <summary>
    /// Timing helpers for Cesario promises: delay, frame-delay, timeout, and never.
    ///
    /// One instance is expected per scene alongside <see cref="PromiseFactory"/>.
    /// Assign <c>Factory</c> in the inspector.
    ///
    /// Concurrent delays with different durations are supported. Each schedule records
    /// a due time (or due frame) and kicks a deferred flush; the flush settles every
    /// entry that is due. Multiple flushes are harmless.
    ///
    /// All helpers return ordinary <see cref="Promise"/> instances from the factory
    /// pool — call <c>Factory.Return</c> when you are finished with them, same as any
    /// other promise.
    /// </summary>
    public class PromiseDelayRunner : UdonSharpBehaviour
    {
        [Header("Dependencies")]
        public PromiseFactory Factory;

        /// <summary>
        /// Resolves the scene's PromiseDelayRunner from the auto-injected PromiseSystem.
        /// </summary>
        public static PromiseDelayRunner GetInstance()
        {
            GameObject go = GameObject.Find("PromiseSystem");
            if (go != null)
            {
                PromiseDelayRunner instance = go.GetComponentInChildren<PromiseDelayRunner>();
                if (instance != null) return instance;
                return go.GetComponent<PromiseDelayRunner>();
            }

            Debug.LogError("[PromiseDelayRunner] PromiseSystem is unavailable. Cesario auto-injection should provide it in Play Mode/build.");
            return null;
        }

        /// <summary>
        /// Convenience singleton accessor. Equivalent to <see cref="GetInstance"/>.
        /// </summary>
        public static PromiseDelayRunner Instance
        {
            get { return GetInstance(); }
        }

        private bool EnsureFactory()
        {
            if (Factory == null) Factory = PromiseFactory.GetInstance();
            return Factory != null;
        }

        #region Seconds queue
        private Promise[] _secPromises = new Promise[8];
        private bool[] _secFulfill = new bool[8];
        private object[] _secValues = new object[8];
        private float[] _secDue = new float[8];
        private int _secCount = 0;
        #endregion

        # region Frames Queue
        private Promise[] _framePromises = new Promise[8];
        private bool[] _frameFulfill = new bool[8];
        private object[] _frameValues = new object[8];
        private int[] _frameDue = new int[8];
        private int _frameCount = 0;
        #endregion
        
        
        # region Public Helpers
        /// <summary>
        /// Returns a promise that fulfills with <c>null</c> after
        /// <paramref name="seconds"/> seconds.
        /// </summary>
        public Promise Delay(float seconds)
        {
            return ScheduleSeconds(seconds, true, null);
        }

        /// <summary>
        /// Returns a promise that fulfills with <c>null</c> after
        /// <paramref name="frames"/> frames.
        /// </summary>
        public Promise DelayFrames(int frames)
        {
            return ScheduleFrames(frames, true, null);
        }

        /// <summary>
        /// Returns a promise that rejects after <paramref name="seconds"/> seconds.
        /// If <paramref name="reason"/> is null, the reason is the string <c>"timeout"</c>.
        /// </summary>
        public Promise DelayReject(float seconds, object reason)
        {
            if (reason == null) reason = "timeout";
            return ScheduleSeconds(seconds, false, reason);
        }

        /// <summary>
        /// Returns a promise that rejects after <paramref name="frames"/> frames.
        /// If <paramref name="reason"/> is null, the reason is the string <c>"timeout"</c>.
        /// </summary>
        public Promise DelayRejectFrames(int frames, object reason)
        {
            if (reason == null) reason = "timeout";
            return ScheduleFrames(frames, false, reason);
        }

        /// <summary>
        /// Settles like <paramref name="inner"/>, or rejects with <c>"timeout"</c>
        /// if <paramref name="inner"/> takes longer than <paramref name="seconds"/>.
        /// Equivalent to <c>Factory.Race(inner, DelayReject(seconds, "timeout"))</c>.
        /// </summary>
        public Promise Timeout(Promise inner, float seconds)
        {
            if (!EnsureFactory())
            {
                Debug.LogError("[PromiseDelayRunner] Could not resolve a PromiseFactory. Ensure a PromiseSystem exists in the scene.");
                return null;
            }

            if (inner == null)
                return Factory.Rejected("Timeout called with null promise");

            return Factory.Race(new Promise[]
            {
                inner,
                DelayReject(seconds, "timeout")
            });
        }

        /// <summary>
        /// Returns a promise that never settles. Useful as a placeholder or to
        /// disable one arm of a <see cref="PromiseFactory.Race"/>.
        /// </summary>
        public Promise Never()
        {
            if (!EnsureFactory())
            {
                Debug.LogError("[PromiseDelayRunner] Could not resolve a PromiseFactory. Ensure a PromiseSystem exists in the scene.");
                return null;
            }
            return Factory.Create();
        }

        /// <summary>
        /// Calls off a scheduled delay and releases it back to the factory pool.
        ///
        /// Use this instead of <c>Factory.Return(p)</c> for a still-pending delay: a
        /// plain return would hand the promise object back to the pool while this
        /// runner's queue still holds it, and a later flush would then settle whichever
        /// flow picked the recycled object out of the pool. Removing the queue entries
        /// first is what makes the release safe.
        ///
        /// A delay that has already settled is a no-op: its flushed entry is gone and
        /// its queued handler is responsible for returning it.
        /// </summary>
        public void Cancel(Promise p, object reason)
        {
            if (p == null || !p.IsPending()) return;

            Forget(p);
            p.Cancel(reason);

            if (Factory != null) Factory.Return(p);
        }
        
        #endregion

        #region Queue removal

        /// <summary>
        /// Drops every queue entry that points at <paramref name="p"/>. Entries are
        /// nulled rather than compacted here; the next flush already skips null slots and
        /// compacts the survivors.
        /// </summary>
        private void Forget(Promise p)
        {
            for (int i = 0; i < _secCount; i++)
            {
                if (_secPromises[i] != p) continue;
                _secPromises[i] = null;
                _secValues[i] = null;
            }

            for (int i = 0; i < _frameCount; i++)
            {
                if (_framePromises[i] != p) continue;
                _framePromises[i] = null;
                _frameValues[i] = null;
            }
        }
        #endregion
        
        #region Scheduling
        private Promise ScheduleSeconds(float seconds, bool fulfill, object value)
        {
            if (!EnsureFactory())
            {
                Debug.LogError("[PromiseDelayRunner] Could not resolve a PromiseFactory. Ensure a PromiseSystem exists in the scene.");
                return null;
            }

            if (seconds < 0f) seconds = 0f;

            var p = Factory.Create();
            if (p == null) return null;

            if (_secCount >= _secPromises.Length) GrowSeconds();

            _secPromises[_secCount] = p;
            _secFulfill[_secCount] = fulfill;
            _secValues[_secCount] = value;
            _secDue[_secCount] = Time.time + seconds;
            _secCount++;

            SendCustomEventDelayedSeconds(nameof(FlushSeconds), seconds);
            return p;
        }

        private Promise ScheduleFrames(int frames, bool fulfill, object value)
        {
            if (!EnsureFactory())
            {
                Debug.LogError("[PromiseDelayRunner] Could not resolve a PromiseFactory. Ensure a PromiseSystem exists in the scene.");
                return null;
            }

            if (frames < 0) frames = 0;

            var p = Factory.Create();
            if (p == null) return null;

            if (_frameCount >= _framePromises.Length) GrowFrames();

            _framePromises[_frameCount] = p;
            _frameFulfill[_frameCount] = fulfill;
            _frameValues[_frameCount] = value;
            _frameDue[_frameCount] = Time.frameCount + frames;
            _frameCount++;

            SendCustomEventDelayedFrames(nameof(FlushFrames), frames);
            return p;
        }
        #endregion

        #region Flush (settle everything that is due)
        /// <summary>
        /// Settles every seconds-queue entry whose due time has been reached.
        /// Safe to call spuriously — entries that are not yet due are left alone.
        /// </summary>
        public void FlushSeconds()
        {
            if (_secCount == 0) return;

            var now = Time.time;
            var write = 0;

            for (var i = 0; i < _secCount; i++)
            {
                var p = _secPromises[i];
                if (p == null) continue;

                if (_secDue[i] <= now + 0.005f)
                {
                    if (p.IsPending())
                    {
                        if (_secFulfill[i]) p.Resolve(_secValues[i]);
                        else p.Reject(_secValues[i]);
                    }
                    _secPromises[i] = null;
                    _secValues[i] = null;
                }
                else
                {
                    if (write != i)
                    {
                        _secPromises[write] = _secPromises[i];
                        _secFulfill[write] = _secFulfill[i];
                        _secValues[write] = _secValues[i];
                        _secDue[write] = _secDue[i];
                        _secPromises[i] = null;
                        _secValues[i] = null;
                    }
                    write++;
                }
            }

            _secCount = write;

            if (_secCount > 0)
            {
                float minRemaining = _secDue[0] - now;
                for (int i = 1; i < _secCount; i++)
                {
                    float rem = _secDue[i] - now;
                    if (rem < minRemaining) minRemaining = rem;
                }
                if (minRemaining < 0.005f) minRemaining = 0.005f;
                SendCustomEventDelayedSeconds(nameof(FlushSeconds), minRemaining);
            }
        }

        /// <summary>
        /// Settles every frames-queue entry whose due frame has been reached.
        /// </summary>
        public void FlushFrames()
        {
            if (_frameCount == 0) return;

            var now = Time.frameCount;
            var write = 0;

            for (var i = 0; i < _frameCount; i++)
            {
                var p = _framePromises[i];
                if (p == null) continue;

                if (_frameDue[i] <= now)
                {
                    if (p.IsPending())
                    {
                        if (_frameFulfill[i]) p.Resolve(_frameValues[i]);
                        else p.Reject(_frameValues[i]);
                    }
                    _framePromises[i] = null;
                    _frameValues[i] = null;
                }
                else
                {
                    if (write != i)
                    {
                        _framePromises[write] = _framePromises[i];
                        _frameFulfill[write] = _frameFulfill[i];
                        _frameValues[write] = _frameValues[i];
                        _frameDue[write] = _frameDue[i];
                        _framePromises[i] = null;
                        _frameValues[i] = null;
                    }
                    write++;
                }
            }

            _frameCount = write;

            if (_frameCount > 0)
            {
                int minRemaining = _frameDue[0] - now;
                for (int i = 1; i < _frameCount; i++)
                {
                    int rem = _frameDue[i] - now;
                    if (rem < minRemaining) minRemaining = rem;
                }
                if (minRemaining < 1) minRemaining = 1;
                SendCustomEventDelayedFrames(nameof(FlushFrames), minRemaining);
            }
        }
        #endregion
        
        #region Growth
        private void GrowSeconds()
        {
            var n = _secPromises.Length * 2;
            var np = new Promise[n];
            var nf = new bool[n];
            var nv = new object[n];
            var nd = new float[n];
            _secPromises.CopyTo(np, 0);
            _secFulfill.CopyTo(nf, 0);
            _secValues.CopyTo(nv, 0);
            _secDue.CopyTo(nd, 0);
            _secPromises = np;
            _secFulfill = nf;
            _secValues = nv;
            _secDue = nd;
        }

        private void GrowFrames()
        {
            var n = _framePromises.Length * 2;
            var np = new Promise[n];
            var nf = new bool[n];
            var nv = new object[n];
            var nd = new int[n];
            _framePromises.CopyTo(np, 0);
            _frameFulfill.CopyTo(nf, 0);
            _frameValues.CopyTo(nv, 0);
            _frameDue.CopyTo(nd, 0);
            _framePromises = np;
            _frameFulfill = nf;
            _frameValues = nv;
            _frameDue = nd;
        }
        #endregion
    }
}