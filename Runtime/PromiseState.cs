// Copyright 2026 Ayase Minori and Bright Labs
// Licensed under MIT License
namespace Cesario
{
    /// <summary>
    /// Represents a state of a Promise. The first three are conformant to the
    /// Promises/A+ specification; <see cref="Cancelled"/> is Cesario's own fourth
    /// terminal state, because the spec has no notion of cancellation.
    /// </summary>
    public enum PromiseState
    {
        /// <summary>
        /// Represents a Promise that is still waiting to be fulfilled, rejected or cancelled.
        /// </summary>
        Pending,
        /// <summary>
        /// Represents a Promise that is fulfilled and has a resulting value ready.
        /// </summary>
        Fulfilled,
        /// <summary>
        /// Represents a Promise that has rejected, with the error value.
        /// </summary>
        Rejected,
        /// <summary>
        /// Represents a Promise that was cancelled by its owner, with the optional
        /// cancellation reason in <c>Value</c>.
        ///
        /// Terminal and distinct from <see cref="Rejected"/> so that a consumer can tell
        /// "this failed" from "this was called off". It dispatches to the SAME reject
        /// handler queue as <see cref="Rejected"/>: a cancellation handler is written as a
        /// <c>Catch</c>, which keeps a migration off the cancellation path to a one-word
        /// change at each call site instead of a restructure. Use
        /// <c>Promise.IsCancelled()</c> inside that handler when the two must diverge.
        ///
        /// Cancellation is never diagnosed as unhandled — an owner cancelling work that
        /// nobody was waiting on is the normal case, not a mistake.
        /// </summary>
        Cancelled
    }
}