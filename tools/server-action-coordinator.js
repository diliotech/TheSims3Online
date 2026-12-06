// Claims are kept until every actual recipient drains its local group.
class ActionCoordinator {
  constructor({finalize = () => {}, reject = () => {}, grant = () => {}, compareDrain = () => {}, now = Date.now} = {}) {
    this.actions = new Map(); this.resources = new Map(); this.pending = new Map();
    this.finalize = finalize; this.reject = reject; this.grant = grant; this.now = now;
    this.compareDrain = compareDrain;
  }
  key(event) {return `${event.sim}:${event.actor}`;}
  conflicts(claims) {return [...new Set(claims.map(claim => this.resources.get(claim)).filter(Boolean))];}
  propose(event, claims, sessions) {
    const key = this.key(event), previous = this.actions.get(key);
    if (previous) return {existing: previous, granted: !previous.stopped && !previous.finalized};
    if (this.pending.has(key)) return {deferred: true};
    const conflicts = this.conflicts(claims);
    if (conflicts.length) {
      if (this.pending.size < 128) {
        // The client has already queued this command. Keep its place until
        // the current interaction drains instead of canceling the queued one.
        this.pending.set(key, {event, claims, sessions: new Set(sessions), queuedAt: performance.now()});
        return {deferred: true};
      }
      return {rejected: true, reason: 'action-resources-busy'};
    }
    const action = {event, claims, expected: new Set(sessions), receipts: new Map(), ownerCompleted: false, stopped: false, finalized: false, stoppedAt: 0};
    this.actions.set(key, action); for (const claim of claims) this.resources.set(claim, action);
    return {granted: true, action};
  }
  busy(sim) {return this.resources.has(`sim:${sim}`);}
  finishPending(event, reason) {
    const key = this.key(event), waiting = this.pending.get(key); if (!waiting) return;
    this.pending.delete(key);
    // Keep a terminal identity just like admitted groups: retries must never
    // recreate a canceled, expired or disconnected unstarted root.
    this.actions.set(key, {event: waiting.event, claims: waiting.claims, expected: new Set(), receipts: new Map(),
      ownerCompleted: false, stopped: true, finalized: true, stoppedAt: this.now()});
    if (reason) this.reject(waiting.event, reason);
    this.finalize(waiting.event);
  }
  lifecycle(event) {
    const key = this.key(event), status = Number(BigInt(event.target) & 0xffffffffn), action = this.actions.get(key);
    if (!action) {
      if (status === 3 || status === 4) this.finishPending(event);
      return;
    }
    if (status === 2) action.ownerCompleted = true;
    if (status === 3 || status === 4) {action.stopped = true; action.stoppedAt ||= this.now();}
  }
  drained(event, session, posture) {
    const action = this.actions.get(this.key(event)); if (!action || action.finalized) return;
    if (!action.expected.has(session)) throw Error('unexpected-drain-reporter');
    if (!action.receipts.has(session)) action.receipts.set(session, posture);
    this.maybeFinalize(action);
  }
  maybeFinalize(action) {
    if (action.finalized || ![...action.expected].every(session => action.receipts.has(session))) return;
    action.finalized = true;
    if (!action.stopped) {
      const samples = [...action.expected].map(session => action.receipts.get(session)).filter(value => value !== undefined);
      if (new Set(samples).size > 1) this.compareDrain(action.event, samples);
    }
    for (const claim of action.claims) if (this.resources.get(claim) === action) this.resources.delete(claim);
    this.finalize(action.event); this.flush();
  }
  depart(session, sim) {
    const involvesDepartingSim = entry => entry.event.source === session ||
      entry.claims.includes(`sim:${sim}`) || entry.event.rideDriver === sim;
    // Normalize every pending recipient before releasing any active group:
    // maybeFinalize can flush and synchronously grant a waiting successor.
    for (const waiting of [...this.pending.values()]) {
      if (waiting.event.source === session) this.finishPending(waiting.event, 'source-disconnected');
      else if (involvesDepartingSim(waiting)) this.finishPending(waiting.event, 'participant-disconnected');
      else waiting.sessions.delete(session);
    }
    const affected = [];
    for (const action of this.actions.values()) {
      if (action.finalized) continue;
      const removed = action.expected.delete(session), participant = involvesDepartingSim(action);
      if (removed || participant) {
        // The relay can discard a departing owner's queued lifecycle frame.
        // Issue the stop from the server even if that owner already canceled.
        if (participant) {
          action.stopped = true;
          action.stoppedAt ||= this.now();
          this.reject(action.event, 'participant-disconnected');
        }
        affected.push(action);
      }
    }
    for (const action of affected) this.maybeFinalize(action);
  }
  flush() {
    if (this.joinWaiting) return;
    for (const [key, waiting] of [...this.pending]) {
      if (this.pending.get(key) !== waiting) continue;
      if (this.conflicts(waiting.claims).length) continue;
      this.pending.delete(key); const result = this.propose(waiting.event, waiting.claims, waiting.sessions);
      if (result.granted) {
        result.action.queueMs = Math.round(performance.now() - waiting.queuedAt);
        this.grant(waiting.event, result.action);
      }
    }
  }
}
module.exports = {ActionCoordinator};
