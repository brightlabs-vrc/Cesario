// Copyright 2026 Ayase Minori and Bright Labs
// Licensed under MIT License
using UdonSharp;
using UnityEngine;

namespace Cesario
{
    /// <summary>
    /// Creates <see cref="Promise"/> instances and wires them to a
    /// <see cref="PromiseScheduler"/> automatically, so callers can't forget to
    /// assign <c>Promise.Scheduler</c> before use.
    ///
    /// One instance is expected per scene. Cesario's build-time injector provides the
    /// canonical PromiseSystem prefab, which wires <c>PromisePrefab</c>, <c>CombinatorPrefab</c>,
    /// and <c>Scheduler</c>.
    ///
    /// Both promises and combinators are pooled to avoid repeated Instantiate/Destroy
    /// costs. Call <see cref="Return"/> when you are finished with a promise so it can
    /// be reused. Combinators return themselves automatically once every input they
    /// were tracking has settled - see <see cref="PromiseCombinator"/> for why that's
    /// not the same moment the outer promise settles.
    /// </summary>
    public class PromiseFactory : UdonSharpBehaviour
    {
        [Header("Prefabs")]
        public GameObject PromisePrefab;
        public GameObject CombinatorPrefab;
        public PromiseScheduler Scheduler;

        [Header("Promise Pool")]
        [Tooltip("Number of promises created up-front at Start.")]
        public int InitialPoolSize = 16;
        [Tooltip("Soft maximum. Beyond this, excess promises are destroyed instead of pooled.")]
        public int MaxPoolSize = 64;

        [Header("Combinator Pool")]
        [Tooltip("Number of All/Race/AllSettled/Any coordinators created up-front at Start.")]
        public int InitialCombinatorPoolSize = 4;
        [Tooltip("Soft maximum for combinator pool.")]
        public int MaxCombinatorPoolSize = 16;

        private Promise[] _pool;
        private int _poolCount = 0;

        private PromiseCombinator[] _combinatorPool;
        private int _combinatorPoolCount = 0;

        public int PoolAvailableCount { get { return _poolCount; } }
        public int CombinatorPoolAvailableCount { get { return _combinatorPoolCount; } }

        /// <summary>
        /// Resolves the scene's PromiseFactory from the auto-injected PromiseSystem.
        /// </summary>
        public static PromiseFactory GetInstance()
        {
            GameObject go = GameObject.Find("PromiseSystem");
            if (go != null)
            {
                PromiseFactory instance = go.GetComponentInChildren<PromiseFactory>();
                if (instance != null) return instance;
                return go.GetComponent<PromiseFactory>();
            }

            Debug.LogError("[PromiseFactory] PromiseSystem is unavailable. Cesario auto-injection should provide it in Play Mode/build.");
            return null;
        }

        /// <summary>
        /// Convenience singleton accessor. Equivalent to <see cref="GetInstance"/>.
        /// </summary>
        public static PromiseFactory Instance
        {
            get { return GetInstance(); }
        }

        void Start()
        {

            if (PromisePrefab == null || CombinatorPrefab == null || Scheduler == null)
            {
                Debug.LogError($"[PromiseFactory] '{name}' has unassigned references: PromisePrefab={PromisePrefab}, CombinatorPrefab={CombinatorPrefab}, Scheduler={Scheduler}.");
                return;
            }

            _pool = new Promise[MaxPoolSize];
            for (var i = 0; i < InitialPoolSize; i++)
                Return(CreateNew());

            _combinatorPool = new PromiseCombinator[MaxCombinatorPoolSize];
            for (var i = 0; i < InitialCombinatorPoolSize; i++)
                ReturnCombinator(CreateNewCombinator());
        }

        #region Pooling

        /// <summary>
        /// Returns a new (or recycled) pending Promise wired to this factory's scheduler.
        /// Prefer this over instantiating a Promise directly.
        ///
        /// Returns null (with a logged error) if <see cref="Start"/> has not run yet or
        /// bailed on missing references — the pool arrays do not exist until then, and a
        /// consumer dereferencing the result would fault far from the real cause. Every
        /// caller here already propagates a null return, matching how
        /// <c>Promise.Chain</c> handles a missing Factory.
        /// </summary>
        public Promise Create()
        {
            if (_pool == null)
            {
                Debug.LogError($"[PromiseFactory] '{name}' cannot Create() - its pool is not ready. Assign PromisePrefab, CombinatorPrefab and Scheduler, and do not call before Start() has run.");
                return null;
            }

            Promise p;
            if (_poolCount > 0)
            {
                _poolCount--;
                p = _pool[_poolCount];
                _pool[_poolCount] = null;
                p.gameObject.SetActive(true);
                p.ResetState();
            }
            else
            {
                p = CreateNew();
            }
            return p;
        }

        private Promise CreateNew()
        {
            var go = Instantiate(PromisePrefab, transform);
            var p = go.GetComponent<Promise>();
            p.Scheduler = Scheduler;
            p.Factory = this;
            return p;
        }

        /// <summary>
        /// Returns a promise to the pool so it can be reused. Call this only when you
        /// are certain no other Then/Catch/Chain subscriber is still waiting on it -
        /// in practice, this usually means promises you created and consumed
        /// privately, not ones you handed out to other code via Chain.
        /// </summary>
        public void Return(Promise p)
        {
            if (p == null) return;

            if (_poolCount >= MaxPoolSize)
            {
                Destroy(p.gameObject);
                return;
            }

            p.ResetState();
            p.gameObject.SetActive(false);
            _pool[_poolCount] = p;
            _poolCount++;
        }

        /// <summary>
        /// Creates an already-fulfilled Promise. Useful for chain handlers that
        /// need to return a settled value wrapped for assimilation.
        /// </summary>
        public Promise Fulfilled(object value)
        {
            var p = Create();
            if (p != null) p.Resolve(value);
            return p;
        }

        /// <summary>
        /// Creates an already-rejected Promise. The idiomatic way to re-reject
        /// from a chain handler - returning normally otherwise means "recovered"
        /// per the Promises/A+ spec.
        /// </summary>
        public Promise Rejected(object reason)
        {
            var p = Create();
            if (p != null) p.Reject(reason);
            return p;
        }

        /// <summary>
        /// Creates an already-cancelled Promise. The counterpart to
        /// <see cref="Fulfilled"/> / <see cref="Rejected"/>, and what a chain handler
        /// assigns to <c>ChainResultAdoptee</c> to call off the rest of the chain rather
        /// than fail it. The consumer observes <c>PromiseState.Cancelled</c> on the
        /// continuation rather than a rejection carrying a reason string.
        /// </summary>
        public Promise Cancelled()
        {
            return Cancelled(null);
        }

        /// <summary>
        /// Creates an already-cancelled Promise carrying the given reason, which the
        /// continuation's <c>Catch</c> handler reads as <c>IncomingPromise.Value</c>.
        /// </summary>
        public Promise Cancelled(object reason)
        {
            var p = Create();
            if (p != null) p.Cancel(reason);
            return p;
        }
        
        #endregion
        
        #region Combinator Pooling

        private PromiseCombinator AcquireCombinator()
        {
            // Same readiness rule as Create(): _combinatorPool does not exist until Start
            // has run, and the combinators below all dereference it.
            if (_combinatorPool == null)
            {
                Debug.LogError($"[PromiseFactory] '{name}' cannot acquire a combinator - its pool is not ready. See the Create() error for the cause.");
                return null;
            }

            PromiseCombinator c;
            if (_combinatorPoolCount > 0)
            {
                _combinatorPoolCount--;
                c = _combinatorPool[_combinatorPoolCount];
                _combinatorPool[_combinatorPoolCount] = null;
                c.gameObject.SetActive(true);
                c.ResetState();
            }
            else
            {
                c = CreateNewCombinator();
            }
            c.Factory = this;
            return c;
        }

        private PromiseCombinator CreateNewCombinator()
        {
            var go = Instantiate(CombinatorPrefab, transform);
            return go.GetComponent<PromiseCombinator>();
        }

        /// <summary>
        /// Returns a combinator to the pool. Called automatically by
        /// <see cref="PromiseCombinator"/> once every input it was tracking has
        /// settled.
        /// </summary>
        public void ReturnCombinator(PromiseCombinator c)
        {
            if (c == null) return;

            if (_combinatorPoolCount >= MaxCombinatorPoolSize)
            {
                Destroy(c.gameObject);
                return;
            }

            c.ResetState();
            c.gameObject.SetActive(false);
            _combinatorPool[_combinatorPoolCount] = c;
            _combinatorPoolCount++;
        }
        #endregion
        
        #region Combinators

        /// <summary>
        /// True when a settled input must be counted as a failure by the combinators.
        ///
        /// <see cref="PromiseState.Cancelled"/> belongs here, not because cancelling is
        /// failing but because cancellation dispatches to the reject queue — a combinator
        /// subscribes via <c>Catch</c>, which fires for both. Scanning only for
        /// <see cref="PromiseState.Rejected"/> would instead leave a cancelled input in
        /// the pending count forever, since no callback is coming to decrement it: the
        /// combinator would leak and its result promise would never settle.
        /// </summary>
        private static bool IsFailureState(Promise p)
        {
            return p.State == PromiseState.Rejected || p.State == PromiseState.Cancelled;
        }
        
        /// <summary>
        /// Returns a promise that fulfills when every input fulfills.
        /// The fulfilled value is an <c>object[]</c> containing the results in the
        /// same order as the input array. Rejects as soon as any input rejects
        /// (with that rejection reason).
        ///
        /// Null entries are treated as already fulfilled with <c>null</c>.
        /// An empty or null array fulfills immediately with an empty <c>object[]</c>.
        /// </summary>
        public Promise All(Promise[] promises)
        {
            if (promises == null || promises.Length == 0)
                return Fulfilled(new object[0]);

            var result = Create();
            if (result == null) return null;

            var results = new object[promises.Length];
            var pending = 0;
            var anyRejected = false;
            object rejectReason = null;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null)
                {
                    results[i] = null;
                    continue;
                }

                if (IsFailureState(p))
                {
                    anyRejected = true;
                    rejectReason = p.Value;
                    break;
                }

                if (p.State == PromiseState.Fulfilled)
                    results[i] = p.Value;
                else
                    pending++;
            }

            if (anyRejected)
            {
                result.Reject(rejectReason);
                return result;
            }

            if (pending == 0)
            {
                result.Resolve(results);
                return result;
            }

            var tracker = AcquireCombinator();
            if (tracker == null) return null;
            tracker.Result = result;
            tracker.Inputs = promises;
            tracker.Results = results;
            tracker.Remaining = pending;
            tracker.Mode = CombinatorMode.All;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null || p.IsSettled()) continue;
                p.Then(tracker, nameof(PromiseCombinator.OnOneFulfilled));
                p.Catch(tracker, nameof(PromiseCombinator.OnOneRejected));
            }

            return result;
        }

        /// <summary>
        /// Returns a promise that settles as soon as the first input settles
        /// (either fulfills or rejects). The value/reason is taken from the winner.
        ///
        /// An empty or null array rejects with a descriptive reason (the spec leaves
        /// this case as "never settles" - we deliberately diverge, since an
        /// aggregator that can never complete is a bigger footgun in this
        /// environment than a clear immediate rejection).
        /// </summary>
        public Promise Race(Promise[] promises)
        {
            if (promises == null || promises.Length == 0)
                return Rejected("Promise.Race called with empty array");

            var result = Create();
            if (result == null) return null;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null) continue;

                if (p.State == PromiseState.Fulfilled)
                {
                    result.Resolve(p.Value);
                    return result;
                }
                if (IsFailureState(p))
                {
                    result.Reject(p.Value);
                    return result;
                }
            }

            var tracker = AcquireCombinator();
            if (tracker == null) return null;
            tracker.Result = result;
            tracker.Inputs = promises;
            tracker.Mode = CombinatorMode.Race;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null || p.IsSettled()) continue;
                p.Then(tracker, nameof(PromiseCombinator.OnOneFulfilled));
                p.Catch(tracker, nameof(PromiseCombinator.OnOneRejected));
            }

            return result;
        }


        /// <summary>
        /// Returns a promise that always fulfills once every input has settled,
        /// regardless of whether individual inputs fulfilled, rejected or were cancelled.
        /// The fulfilled value is an <c>object[][]</c> indexed to match the input array,
        /// where each entry is a two-slot array: <c>entry[0]</c> is a <c>bool</c> (true
        /// if fulfilled) and <c>entry[1]</c> is the value or the reason.
        ///
        /// It is positional rather than a struct because a user-defined data type would
        /// be unbindable in the Udon VM. Read an entry as:
        /// <c>var e = outcomes[i]; var ok = (bool)e[0]; var v = e[1];</c>
        ///
        /// A cancelled input reports <c>entry[0] == false</c>, indistinguishable from a
        /// rejection at this level — the reason string carries the difference only if the
        /// canceller put one there. Use a single promise when that distinction matters.
        ///
        /// Null entries are treated as already fulfilled with <c>null</c>. An empty
        /// or null array fulfills immediately with an empty array.
        /// </summary>
        public Promise AllSettled(Promise[] promises)
        {
            if (promises == null || promises.Length == 0)
                return Fulfilled(new object[0]);

            var result = Create();
            if (result == null) return null;

            var outcomes = new object[promises.Length];
            var pending = 0;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null)
                {
                    var entry = new object[2];
                    entry[0] = true;
                    entry[1] = null;
                    outcomes[i] = entry;
                    continue;
                }

                if (p.State == PromiseState.Fulfilled)
                {
                    var entry = new object[2];
                    entry[0] = true;
                    entry[1] = p.Value;
                    outcomes[i] = entry;
                }
                else if (IsFailureState(p))
                {
                    var entry = new object[2];
                    entry[0] = false;
                    entry[1] = p.Value;
                    outcomes[i] = entry;
                }
                else
                {
                    pending++;
                }
            }

            if (pending == 0)
            {
                result.Resolve(outcomes);
                return result;
            }

            var tracker = AcquireCombinator();
            if (tracker == null) return null;
            tracker.Result = result;
            tracker.Inputs = promises;
            tracker.Results = outcomes;
            tracker.Remaining = pending;
            tracker.Mode = CombinatorMode.AllSettled;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null || p.IsSettled()) continue;
                p.Then(tracker, nameof(PromiseCombinator.OnOneFulfilled));
                p.Catch(tracker, nameof(PromiseCombinator.OnOneRejected));
            }

            return result;
        }

        /// <summary>
        /// Returns a promise that fulfills as soon as the first input fulfills.
        /// Rejects only if every input rejects, with an <c>object[]</c> of all
        /// rejection reasons (indexed to match the input array).
        ///
        /// An empty or null array rejects immediately with an empty reasons array,
        /// matching JS's Promise.any([]) behavior (there's nothing to fulfill from).
        /// </summary>
        public Promise Any(Promise[] promises)
        {
            if (promises == null || promises.Length == 0)
                return Rejected(new object[0]);

            var result = Create();
            if (result == null) return null;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p != null && p.State == PromiseState.Fulfilled)
                {
                    result.Resolve(p.Value);
                    return result;
                }
            }

            var reasons = new object[promises.Length];
            var pending = 0;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null)
                {
                    reasons[i] = null;
                    continue;
                }

                if (IsFailureState(p))
                {
                    reasons[i] = p.Value;
                }
                else
                {
                    pending++;
                }
            }

            if (pending == 0)
            {
                result.Reject(reasons);
                return result;
            }

            var tracker = AcquireCombinator();
            if (tracker == null) return null;
            tracker.Result = result;
            tracker.Inputs = promises;
            tracker.Results = reasons;
            tracker.Remaining = pending;
            tracker.Mode = CombinatorMode.Any;

            for (var i = 0; i < promises.Length; i++)
            {
                var p = promises[i];
                if (p == null || p.IsSettled()) continue;
                p.Then(tracker, nameof(PromiseCombinator.OnOneFulfilled));
                p.Catch(tracker, nameof(PromiseCombinator.OnOneRejected));
            }

            return result;
        }
        #endregion
    }
}