// Copyright 2026 Ayase Minori and Bright Labs
// Licensed under MIT License
using UdonSharp;
using UnityEngine;

namespace Cesario
{
    /// <summary>
    /// Owns the deferred-dispatch queue for <see cref="Promise"/>. Callback invocation
    /// is never performed synchronously by <c>Promise.Resolve</c>/<c>Reject</c> — it is
    /// handed off to this scheduler and flushed a frame later, so that subscribers are
    /// never called within the same turn that settled the promise.
    ///
    /// Dispatch goes through <c>SetProgramVariable</c> + <c>SendCustomEvent</c> rather
    /// than typed calls, since U# does not support custom interfaces. Every Then/Catch
    /// target needs a public <c>Promise IncomingPromise</c> field; every Chain target
    /// additionally needs a public <c>object ChainResult</c> field (and optionally
    /// <c>Promise ChainResultAdoptee</c>).
    ///
    /// Whether a target declares <c>IncomingPromise</c> is a property of the behaviour
    /// type, not of any one subscription, so it is checked once when the subscription is
    /// admitted to a queue and never again. <see cref="FlushQueue"/> therefore only
    /// writes the slot: it cannot skip that write, because a target may have several
    /// subscriptions queued in the same batch and each event must observe its own
    /// promise.
    ///
    /// NOTE: chain handler dispatch is NOT wrapped in try/catch. UdonSharp does not
    /// support try/catch/finally at all - Udon itself has no exception-handling
    /// mechanism, so a throwing handler is a hard compiler error
    /// (System.NotSupportedException at build time), not something that can be caught
    /// and converted into a rejection. Promises/A+ 2.2.7.2 (handler exceptions become
    /// rejections) is therefore not implementable for as long as Cesario targets
    /// UdonSharp - if a chain handler can fail, catch the failure condition yourself
    /// with an ordinary if-check and call Reject or set ChainResultAdoptee explicitly.
    /// </summary>
    public class PromiseScheduler : UdonSharpBehaviour
    {
        #region Normal Then/Catch Queue
        
        private UdonSharpBehaviour[] _targets = new UdonSharpBehaviour[32];
        private string[] _events = new string[32];
        private Promise[] _sources = new Promise[32];
        private int _count = 0;
        
        #endregion
        
        #region Chain Queue
        
        private UdonSharpBehaviour[] _chainQueueTargets = new UdonSharpBehaviour[16];
        private string[] _chainQueueFulfillEvents = new string[16];
        private string[] _chainQueueRejectEvents = new string[16];
        private Promise[] _chainQueueSettled = new Promise[16];
        private Promise[] _chainQueueNext = new Promise[16];
        private int _chainQueueCount = 0;
        
        #endregion

        private bool _flushScheduled = false;

        // Memo of targets whose 'IncomingPromise' contract has already been checked.
        // Whether a behaviour declares the field is fixed for the lifetime of that
        // behaviour, so re-reading it per subscription buys nothing; the cache is what
        // keeps the check off the dispatch path entirely rather than merely reducing
        // its frequency. Verified/known-bad alike, so the clean case is as loud as the
        // failure - a silent pass is indistinguishable from a check that never ran.
        //
        // FORWARD HAZARD: entries are strong references and are never released. That is
        // correct while callback targets are scene behaviours living as long as the
        // session, but a target that is destroyed and recreated (a pooled or respawned
        // vehicle, say) would leave a dead entry pinning the old behaviour. Entries are
        // compared by reference, so the new instance is simply verified and appended; the
        // cost is retained memory, not a missed check. If Cesario ever takes transient
        // targets, this needs a prune pass keyed on Unity's null check.
        private UdonSharpBehaviour[] _verifiedTargets = new UdonSharpBehaviour[32];
        private int _verifiedCount = 0;

        /// <summary>
        /// Confirms a callback target really exposes <c>public Promise IncomingPromise</c>,
        /// logging the verdict either way. Call this when a subscription enters a queue —
        /// <c>Then</c>/<c>Catch</c>/<c>Chain</c> reach it via <see cref="Enqueue"/> and
        /// <see cref="EnqueueChain"/> — never from <see cref="FlushQueue"/>.
        ///
        /// Idempotent per target: the first call for a given behaviour reports, later ones
        /// return immediately. Safe because the answer cannot change for the lifetime of
        /// that behaviour, and it means a broken target costs one warning line per session
        /// rather than one per dispatch.
        ///
        /// <paramref name="source"/> is the promise the subscription will eventually
        /// deliver, used as the identity probe for the read-back. Its side effect is a
        /// harmless early write of the same value <see cref="FlushQueue"/> writes again
        /// immediately before firing.
        ///
        /// A target failing this check still receives its callback; it just reads
        /// <c>null</c> from the slot, which is why this is worth reporting at all.
        /// </summary>
        public void VerifyIncomingPromiseContract(UdonSharpBehaviour target, Promise source, string eventName)
        {
            if (target == null || source == null) return;

            for (int i = 0; i < _verifiedCount; i++)
                if (_verifiedTargets[i] == target) return;

            if (_verifiedCount >= _verifiedTargets.Length) GrowVerified();

            // The read-back is the only way to detect a missing field: SetProgramVariable
            // on an undeclared name is silently discarded, so the write alone can never
            // report failure. That round-trip belongs here, at a once-per-target cost,
            // rather than on every dispatch.
            var ok = Promise.InjectIncomingPromise(target, source, eventName);

            _verifiedTargets[_verifiedCount] = target;
            _verifiedCount++;

            if (ok)
            {
                Debug.Log($"[Cesario] IncomingPromise contract OK | Target='{target.name}' Event='{eventName}'");
            }
        }

        /// <summary>
        /// Enqueues a normal Then/Catch callback to be invoked on the next frame.
        /// </summary>
        public void Enqueue(UdonSharpBehaviour target, string eventName, Promise source)
        {
            VerifyIncomingPromiseContract(target, source, eventName);

            if (_count >= _targets.Length) Grow();

            _targets[_count] = target;
            _events[_count] = eventName;
            _sources[_count] = source;
            _count++;

            ScheduleFlush();
        }

        /// <summary>
        /// Enqueues a Chain handler pair. After the handler runs, the scheduler reads
        /// <c>ChainResult</c> / <c>ChainResultAdoptee</c> and settles <paramref name="next"/>.
        /// </summary>
        public void EnqueueChain(
            UdonSharpBehaviour target,
            string onFulfilledEvent,
            string onRejectedEvent,
            Promise settled,
            Promise next)
        {
            VerifyIncomingPromiseContract(target, settled, onFulfilledEvent);

            if (_chainQueueCount >= _chainQueueTargets.Length) GrowChainQueue();

            _chainQueueTargets[_chainQueueCount] = target;
            _chainQueueFulfillEvents[_chainQueueCount] = onFulfilledEvent;
            _chainQueueRejectEvents[_chainQueueCount] = onRejectedEvent;
            _chainQueueSettled[_chainQueueCount] = settled;
            _chainQueueNext[_chainQueueCount] = next;
            _chainQueueCount++;

            ScheduleFlush();
        }

        private void ScheduleFlush()
        {
            if (_flushScheduled) return;
            _flushScheduled = true;
            SendCustomEventDelayedFrames(nameof(FlushQueue), 0);
        }

        /// <summary>
        /// Flushes both the normal and chain queues. Invoked one frame after the first
        /// enqueue of a batch.
        /// </summary>
        public void FlushQueue()
        {
            _flushScheduled = false;

            var normalCount = _count;
            _count = 0;

            for (var i = 0; i < normalCount; i++)
            {
                var target = _targets[i];
                if (target == null) continue;

                // Write only. Whether the target declares the field was settled at enqueue
                // time by VerifyIncomingPromiseContract, and this loop runs once per queued
                // callback, so re-reading the slot here would be a per-dispatch cost to
                // re-confirm a fact that cannot have changed.
                //
                // The write is NOT redundant: a target may have several subscriptions
                // queued in one batch, and each event must observe its own promise.
                target.SetProgramVariable("IncomingPromise", _sources[i]);
                target.SendCustomEvent(_events[i]);
            }

            var chainCountThisFlush = _chainQueueCount;
            _chainQueueCount = 0;

            for (var i = 0; i < chainCountThisFlush; i++)
            {
                var target = _chainQueueTargets[i];
                var next = _chainQueueNext[i];
                if (target == null) continue;

                var settled = _chainQueueSettled[i];
                var eventToFire = settled.State == PromiseState.Fulfilled
                    ? _chainQueueFulfillEvents[i]
                    : _chainQueueRejectEvents[i];

                // Write only; the contract was verified when this subscription was enqueued.
                target.SetProgramVariable("IncomingPromise", settled);
                target.SetProgramVariable("ChainResult", null);
                target.SetProgramVariable("ChainResultAdoptee", null);
                target.SendCustomEvent(eventToFire);

                var adoptee = (Promise)target.GetProgramVariable("ChainResultAdoptee");
                if (adoptee != null)
                {
                    next.Adopt(adoptee);
                }
                else
                {
                    var result = target.GetProgramVariable("ChainResult");
                    next.Resolve(result);
                }
            }
        }

        private void GrowVerified()
        {
            var newTargets = new UdonSharpBehaviour[_verifiedTargets.Length * 2];
            _verifiedTargets.CopyTo(newTargets, 0);
            _verifiedTargets = newTargets;
        }

        private void Grow()
        {
            var newTargets = new UdonSharpBehaviour[_targets.Length * 2];
            var newEvents = new string[_events.Length * 2];
            var newSources = new Promise[_sources.Length * 2];
            _targets.CopyTo(newTargets, 0);
            _events.CopyTo(newEvents, 0);
            _sources.CopyTo(newSources, 0);
            _targets = newTargets;
            _events = newEvents;
            _sources = newSources;
        }

        private void GrowChainQueue()
        {
            var newTargets = new UdonSharpBehaviour[_chainQueueTargets.Length * 2];
            var newFulfill = new string[_chainQueueFulfillEvents.Length * 2];
            var newReject = new string[_chainQueueRejectEvents.Length * 2];
            var newSettled = new Promise[_chainQueueSettled.Length * 2];
            var newNext = new Promise[_chainQueueNext.Length * 2];
            _chainQueueTargets.CopyTo(newTargets, 0);
            _chainQueueFulfillEvents.CopyTo(newFulfill, 0);
            _chainQueueRejectEvents.CopyTo(newReject, 0);
            _chainQueueSettled.CopyTo(newSettled, 0);
            _chainQueueNext.CopyTo(newNext, 0);
            _chainQueueTargets = newTargets;
            _chainQueueFulfillEvents = newFulfill;
            _chainQueueRejectEvents = newReject;
            _chainQueueSettled = newSettled;
            _chainQueueNext = newNext;
        }
    }
}