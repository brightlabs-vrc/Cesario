// Copyright 2026 Ayase Minori and Bright Labs
// Licensed under MIT License
using UdonSharp;
using UnityEngine;

namespace Cesario
{
    /// <summary>
    /// A <c>Promise</c> is an object that represents the eventual completion or failure
    /// of an asynchronous operation. It is similar to a Future in Dart/Java/Kotlin/etc.
    ///
    /// Promises are a state machine with four states — pending, fulfilled, rejected and
    /// cancelled — of which the last three are terminal. Handlers are queued via
    /// <see cref="Then"/>, <see cref="Catch"/> and <see cref="Chain"/>.
    ///
    /// <see cref="PromiseState.Cancelled"/> is Cesario's own addition to the
    /// Promises/A+ triad, and exists because <see cref="Reject"/> cannot serve as a
    /// cancellation mechanism: <see cref="Reject"/> is gated on the resolution lock (a
    /// settled promise is immutable, and an adopting one is not yet resolvable), so a
    /// <see cref="Reject"/> issued to cancel a promise mid-<see cref="Adopt"/> is a total
    /// no-op. <see cref="Cancel"/> deliberately bypasses that gate.
    ///
    /// Callback dispatch is never synchronous. Settlement hands work off to a
    /// <see cref="PromiseScheduler"/>, which defers actual invocation by a frame.
    /// See <see cref="PromiseScheduler"/> for why.
    ///
    /// U# does not support custom interfaces, so all callback dispatch goes through
    /// <c>SendCustomEvent</c> + <c>SetProgramVariable</c>/<c>GetProgramVariable</c>
    /// string-name conventions rather than typed method calls. Every callback target
    /// must expose a public <c>Promise IncomingPromise</c> field; Chain targets
    /// additionally need a public <c>object ChainResult</c> (and optionally
    /// <c>Promise ChainResultAdoptee</c>) field.
    ///
    /// https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Promise
    /// https://promisesaplus.com/
    /// </summary>
    public class Promise : UdonSharpBehaviour
    {
        [System.NonSerialized] public PromiseState State = PromiseState.Pending;
        [System.NonSerialized] public object Value;
        [System.NonSerialized] public PromiseScheduler Scheduler;
        [System.NonSerialized] public PromiseFactory Factory;

        /// <summary>
        /// Read-back slot for this Promise's own Then/Catch subscriptions
        /// (used internally for thenable adoption). Same contract every callback
        /// target follows.
        /// </summary>
        [System.NonSerialized] public Promise IncomingPromise;

        private UdonSharpBehaviour[] _fulfillTargets = new UdonSharpBehaviour[8];
        private string[] _fulfillEvents = new string[8];
        private int _fulfillCount = 0;

        private UdonSharpBehaviour[] _rejectTargets = new UdonSharpBehaviour[8];
        private string[] _rejectEvents = new string[8];
        private int _rejectCount = 0;

        private UdonSharpBehaviour[] _chainTargets = new UdonSharpBehaviour[4];
        private string[] _chainFulfillEvents = new string[4];
        private string[] _chainRejectEvents = new string[4];
        private Promise[] _chainNext = new Promise[4];
        private int _chainCount = 0;

        private bool _adopting = false;

        /// <summary>
        /// Registers a handler that runs when this promise fulfills.
        /// Fire-and-forget — does not return a new promise. Use <see cref="Chain"/>
        /// when you need a continuation.
        ///
        /// A cancelled promise is never fulfilled, so this does not fire for
        /// <see cref="PromiseState.Cancelled"/> — cancellation runs <see cref="Catch"/>
        /// handlers instead. Registering late is still safe: the handler is retained and
        /// fires only on fulfilment, which a cancelled promise can no longer reach.
        /// </summary>
        public void Then(UdonSharpBehaviour target, string onFulfilledEvent)
        {
            if (_fulfillCount >= _fulfillTargets.Length) GrowFulfill();
            _fulfillTargets[_fulfillCount] = target;
            _fulfillEvents[_fulfillCount] = onFulfilledEvent;
            _fulfillCount++;

            if (State == PromiseState.Fulfilled && HasScheduler())
                Scheduler.Enqueue(target, onFulfilledEvent, this);
        }

        /// <summary>
        /// Registers a handler that runs when this promise rejects OR is cancelled.
        /// Fire-and-forget — does not return a new promise.
        ///
        /// <see cref="PromiseState.Cancelled"/> dispatches here rather than to a third
        /// queue, so a cancellation handler keeps its place and a Catch registered after
        /// the fact still fires — matching how a late Catch behaves on an already-rejected
        /// promise. Read <c>IncomingPromise.IsCancelled()</c> inside the handler to tell
        /// the two apart.
        /// </summary>
        public void Catch(UdonSharpBehaviour target, string onRejectedEvent)
        {
            if (_rejectCount >= _rejectTargets.Length) GrowReject();
            _rejectTargets[_rejectCount] = target;
            _rejectEvents[_rejectCount] = onRejectedEvent;
            _rejectCount++;

            if ((State == PromiseState.Rejected || State == PromiseState.Cancelled) && HasScheduler())
                Scheduler.Enqueue(target, onRejectedEvent, this);
        }

        /// <summary>
        /// Registers a chained handler pair and returns a new Promise settled by
        /// whichever event fires. The firing handler must write its result into
        /// <c>target.ChainResult</c> before its event method returns — the scheduler
        /// reads it back afterward and resolves the returned promise with it.
        /// Returning a Promise via <c>ChainResultAdoptee</c> causes the next promise
        /// to adopt it instead of settling immediately.
        ///
        /// Cancellation propagates: chaining off a <see cref="PromiseState.Cancelled"/>
        /// promise returns an already-cancelled <c>next</c>. This is done BEFORE the
        /// handler is dispatched, so that the settle the scheduler performs from the
        /// handler's <c>ChainResult</c> is a no-op — otherwise a handler that writes no
        /// adoptee would fulfil the continuation with null, i.e. run the next step of a
        /// race after the race was called off. The trade-off is that cancellation is not
        /// recoverable through a chain; to carry on from a cancelled promise, branch
        /// explicitly instead of returning an adoptee.
        /// </summary>
        public Promise Chain(UdonSharpBehaviour target, string onFulfilledEvent, string onRejectedEvent)
        {
            if (Factory == null)
            {
                Debug.LogError($"[Promise] '{name}' has no Factory assigned - cannot Chain.");
                return null;
            }

            var next = Factory.Create();
            if (next == null) return null;

            if (_chainCount >= _chainTargets.Length) GrowChain();
            _chainTargets[_chainCount] = target;
            _chainFulfillEvents[_chainCount] = onFulfilledEvent;
            _chainRejectEvents[_chainCount] = onRejectedEvent;
            _chainNext[_chainCount] = next;
            _chainCount++;

            if (IsSettled() && HasScheduler())
            {
                PropagateCancellationToChains();
                Scheduler.EnqueueChain(target, onFulfilledEvent, onRejectedEvent, this, next);
            }

            return next;
        }

        /// <summary>
        /// Settles this promise as fulfilled with the given value. A no-op if the
        /// promise has already settled (fulfilled or rejected) — per spec, a promise
        /// may only transition out of pending once.
        /// </summary>
        public void Resolve(object value)
        {
            if (State != PromiseState.Pending || _adopting) return;

            State = PromiseState.Fulfilled;
            Value = value;

            if (!HasScheduler()) return;
            DispatchAll();
        }

        /// <summary>
        /// Settles this promise by waiting on another Promise instead of a plain
        /// value. The explicit alternative to detecting "is value a Promise" inside
        /// <see cref="Resolve"/> — U#'s compiler crashes on <c>value as Promise</c>
        /// type-checks, so callers that know they have a Promise-typed result call
        /// this directly instead of <see cref="Resolve"/>.
        ///
        /// Per Promises/A+ 2.3.1, adopting oneself is rejected with a TypeError-style
        /// reason rather than allowed to proceed - without this guard, a promise
        /// adopted with itself would sit adopting forever (subscribing to its own
        /// Then/Catch, which can never fire since it never leaves the pending state).
        /// </summary>
        public void Adopt(Promise inner)
        {
            if (State != PromiseState.Pending || _adopting) return;

            if (inner == this)
            {
                Reject("TypeError: Promise adopted with itself (self-resolution is not allowed)");
                return;
            }

            if (inner == null)
            {
                Resolve(null);
                return;
            }

            _adopting = true;
            inner.Then(this, nameof(OnAdopteeFulfilled));
            inner.Catch(this, nameof(OnAdopteeRejected));
        }

        /// <summary>
        /// Settles this promise as rejected with the given reason. A no-op if already settled.
        ///
        /// NOT a cancellation mechanism. This is gated on the resolution lock (settled
        /// promises are immutable, and an adopting promise is not yet resolvable), which
        /// makes it silently unusable for cancelling work that happens to be mid-
        /// <see cref="Adopt"/>. Use <see cref="Cancel()"/> to call something off.
        /// </summary>
        public void Reject(object reason)
        {
            if (State != PromiseState.Pending || _adopting) return;

            State = PromiseState.Rejected;
            Value = reason;

            if (!HasScheduler())
            {
                // Nothing can be dispatched, so nothing can ever handle this. The
                // deferred audit below needs a scheduler to defer through.
                WarnIfUnhandled();
                return;
            }

            DispatchAll();

            // "Was this ever handled?" cannot be answered at Reject time: a Catch may be
            // attached on the next line, and the documented ChainResultAdoptee idiom
            // creates a rejected promise with zero subscribers that only gets adopted a
            // frame later. Both are handled, so judging now cries wolf on the framework's
            // own idiom. Defer the judgement by exactly the one-frame window callbacks
            // already get - by then every legitimate subscriber has registered itself.
            if (_rejectCount == 0 && _chainCount == 0)
                Scheduler.Enqueue(this, nameof(OnUnhandledRejectionCheck), this);
        }

        /// <summary>
        /// Deferred unhandled-rejection audit, dispatched as an ordinary callback so it
        /// runs one frame after <see cref="Reject"/>. Public and named because the
        /// scheduler reaches it through <c>SendCustomEvent</c>, like every other callback.
        ///
        /// Re-reads state rather than trusting a verdict captured a frame ago: the promise
        /// may have been recycled through <see cref="ResetState"/> and re-settled since.
        /// </summary>
        public void OnUnhandledRejectionCheck()
        {
            if (State != PromiseState.Rejected) return;
            if (_rejectCount > 0 || _chainCount > 0) return;
            WarnIfUnhandled();
        }

        private void WarnIfUnhandled()
        {
            Debug.LogWarning($"[Promise] Unhandled rejection on '{name}': {Value}");
        }

        /// <summary>
        /// Settles this promise as <see cref="PromiseState.Cancelled"/> with no reason.
        /// A no-op if already settled (fulfilled, rejected or cancelled).
        /// </summary>
        public void Cancel()
        {
            Cancel(null);
        }

        /// <summary>
        /// Settles this promise as <see cref="PromiseState.Cancelled"/> with the given
        /// reason, which lands in <c>Value</c> and is readable as
        /// <c>IncomingPromise.Value</c> from a <see cref="Catch"/> handler.
        /// A no-op if already settled.
        ///
        /// Cancel bypasses the resolution lock that gates <see cref="Resolve"/> and
        /// <see cref="Reject"/>, and that bypass is the entire point: a promise mid-
        /// <see cref="Adopt"/> is still cancellable, because the thing being cancelled is
        /// usually waiting on something that will never settle. Clearing
        /// <c>_adopting</c> drops the adoption, and the inner promise's callbacks route
        /// through <see cref="Resolve"/>/<see cref="Reject"/>, which both check State —
        /// so a late adoptee settlement cannot overwrite Cancelled.
        ///
        /// Cancellation is never reported as an unhandled rejection: cancelling work that
        /// nobody was waiting on is the normal case, not a mistake.
        /// </summary>
        public void Cancel(object reason)
        {
            if (State != PromiseState.Pending) return;

            State = PromiseState.Cancelled;
            Value = reason;
            _adopting = false;

            if (!HasScheduler()) return;
            PropagateCancellationToChains();
            DispatchAll();
        }

        /// <summary>
        /// Returns true if the promise is fulfilled, rejected or cancelled — i.e. it can
        /// no longer change state. <see cref="PromiseState.Cancelled"/> counts as settled
        /// because every consumer of a settled promise must treat it as final; use
        /// <see cref="IsCancelled"/> to tell which of the three it is.
        /// </summary>
        public bool IsSettled()
        {
            return State != PromiseState.Pending;
        }

        public bool IsPending() => State == PromiseState.Pending;
        public bool IsFulfilled() => State == PromiseState.Fulfilled;
        public bool IsRejected() => State == PromiseState.Rejected;

        /// <summary>
        /// Returns true if the promise was cancelled via <see cref="Cancel()"/> rather
        /// than failing. This is the check a handler registered with <see cref="Catch"/>
        /// uses to tell a called-off operation from a failed one, since both land in the
        /// same reject queue.
        /// </summary>
        public bool IsCancelled()
        {
            return State == PromiseState.Cancelled;
        }
        
        #region Pooling

        /// <summary>
        /// Resets the promise so it can be returned to the pool and reused.
        /// Called by <see cref="PromiseFactory"/> before handing it out again.
        /// </summary>
        public void ResetState()
        {
            // Snapshot the live counts before zeroing them: only slots below the count can
            // still hold a reference, so clearing that prefix is both correct and cheaper
            // than sweeping whole arrays (which only ever get longer as they grow).
            var liveFulfill = _fulfillCount;
            var liveReject = _rejectCount;
            var liveChain = _chainCount;

            State = PromiseState.Pending;
            Value = null;
            _fulfillCount = 0;
            _rejectCount = 0;
            _chainCount = 0;
            _adopting = false;
            IncomingPromise = null;

            // Clear references so we don't keep dead behaviours alive
            for (int i = 0; i < liveFulfill; i++) _fulfillTargets[i] = null;
            for (int i = 0; i < liveReject; i++) _rejectTargets[i] = null;
            for (int i = 0; i < liveChain; i++)
            {
                _chainTargets[i] = null;
                _chainNext[i] = null;
            }
        }
        
        #endregion
        
        #region Internal adoption handlers

        /// <summary>
        /// Internal adoption handlers — this Promise is itself a Then/Catch target
        /// of the inner Promise it's waiting on, so it follows the same
        /// <c>IncomingPromise</c> read-back convention as everyone else.
        /// </summary>
        public void OnAdopteeFulfilled()
        {
            _adopting = false;
            Resolve(IncomingPromise.Value);
        }

        public void OnAdopteeRejected()
        {
            _adopting = false;

            // A cancelled adoptee propagates as cancellation rather than as failure, so
            // that a chain handed an already-cancelled promise reports the same terminal
            // state its consumer will observe. This is reachable via
            // ChainResultAdoptee = Factory.Cancelled(...).
            if (IncomingPromise != null && IncomingPromise.IsCancelled())
            {
                Cancel(IncomingPromise.Value);
                return;
            }

            Reject(IncomingPromise.Value);
        }

        /// <summary>
        /// Writes <paramref name="source"/> into <paramref name="target"/>'s
        /// <c>IncomingPromise</c> slot before callback dispatch and logs a warning
        /// when the target behaviour does not declare that field.
        /// </summary>
        public static bool InjectIncomingPromise(UdonSharpBehaviour target, Promise source, string eventName)
        {
            if (target == null) return false;
            target.SetProgramVariable("IncomingPromise", source);
            if (source != null && (Promise)target.GetProgramVariable("IncomingPromise") != source)
            {
                Debug.LogWarning(
                    $"[Promise] Callback target '{target.name}' for event '{eventName}' is missing public field 'IncomingPromise'; callback will not receive the settled promise.");
                return false;
            }
            return true;
        }
        
        #endregion

        #region Internals

        private void DispatchAll()
        {
            // Anything that is not Fulfilled dispatches the reject queue — Rejected and
            // Cancelled alike, which is what keeps cancellation handlers written as Catch.
            if (State == PromiseState.Fulfilled)
            {
                for (int i = 0; i < _fulfillCount; i++)
                    Scheduler.Enqueue(_fulfillTargets[i], _fulfillEvents[i], this);
            }
            else
            {
                for (int i = 0; i < _rejectCount; i++)
                    Scheduler.Enqueue(_rejectTargets[i], _rejectEvents[i], this);
            }

            for (int i = 0; i < _chainCount; i++)
                Scheduler.EnqueueChain(_chainTargets[i], _chainFulfillEvents[i], _chainRejectEvents[i], this, _chainNext[i]);
        }

        /// <summary>
        /// Marks every chained continuation as cancelled. Must run BEFORE the chain
        /// handlers are dispatched, because the scheduler settles each <c>next</c> from the
        /// handler's <c>ChainResult</c> as soon as the handler returns: if the handler
        /// writes nothing, that settle is <c>next.Resolve(null)</c>, which would fulfil —
        /// and run the next step of — a chain whose source was already called off. Setting
        /// the state first makes that settle a no-op, per the resolution lock.
        ///
        /// A no-op unless this promise is actually cancelled, and idempotent: a
        /// continuation already cancelled (by an earlier link in the chain, say) is left
        /// as-is, since the first cancellation is the one that matters.
        /// </summary>
        private void PropagateCancellationToChains()
        {
            if (State != PromiseState.Cancelled) return;

            for (int i = 0; i < _chainCount; i++)
            {
                var next = _chainNext[i];
                if (next != null) next.Cancel(Value);
            }
        }

        private bool HasScheduler()
        {
            if (Scheduler != null) return true;
            Debug.LogError($"[Promise] '{name}' has no Scheduler assigned - callback dispatch will fail.");
            return false;
        }

        private void GrowFulfill()
        {
            var newTargets = new UdonSharpBehaviour[_fulfillTargets.Length * 2];
            var newEvents = new string[_fulfillEvents.Length * 2];
            _fulfillTargets.CopyTo(newTargets, 0);
            _fulfillEvents.CopyTo(newEvents, 0);
            _fulfillTargets = newTargets;
            _fulfillEvents = newEvents;
        }

        private void GrowReject()
        {
            var newTargets = new UdonSharpBehaviour[_rejectTargets.Length * 2];
            var newEvents = new string[_rejectEvents.Length * 2];
            _rejectTargets.CopyTo(newTargets, 0);
            _rejectEvents.CopyTo(newEvents, 0);
            _rejectTargets = newTargets;
            _rejectEvents = newEvents;
        }

        private void GrowChain()
        {
            var newTargets = new UdonSharpBehaviour[_chainTargets.Length * 2];
            var newFulfill = new string[_chainFulfillEvents.Length * 2];
            var newReject = new string[_chainRejectEvents.Length * 2];
            var newNext = new Promise[_chainNext.Length * 2];
            _chainTargets.CopyTo(newTargets, 0);
            _chainFulfillEvents.CopyTo(newFulfill, 0);
            _chainRejectEvents.CopyTo(newReject, 0);
            _chainNext.CopyTo(newNext, 0);
            _chainTargets = newTargets;
            _chainFulfillEvents = newFulfill;
            _chainRejectEvents = newReject;
            _chainNext = newNext;
        }
        
        #endregion
    }
}
