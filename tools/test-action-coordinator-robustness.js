const assert = require('node:assert/strict');
const {ActionCoordinator} = require('./server-action-coordinator');

let checks = 0;
const check = (actual, expected, message) => {assert.deepEqual(actual, expected, message); ++checks;};
const event = (id, sim = '1', source = 'A') => ({sim, actor: String(id), source, target: '999'});
function fixture() {
  let time = 1000;
  const finalized = [], rejected = [], granted = [];
  const coordinator = new ActionCoordinator({now: () => time,
    finalize: value => finalized.push(value.actor),
    reject: (value, reason) => rejected.push([value.actor, reason]),
    grant: (value, action) => granted.push([value.actor, {...action, expected: new Set(action.expected)}]),
  });
  return {coordinator, finalized, rejected, granted, advance: milliseconds => {time += milliseconds;}};
}
function prepareSuccessor(f, claims = ['sim:1', 'object:next']) {
  const first = event(1), next = event(2);
  check(f.coordinator.propose(first, ['sim:1', 'object:first'], ['A', 'B']).granted, true, 'initial action admitted');
  f.coordinator.lifecycle({...first, target: '2'});
  f.coordinator.drained(first, 'A');
  check(f.coordinator.propose(next, claims, ['A', 'B']).deferred, true, 'successor waits for actual replicas');
  return {first, next};
}

// A viewer disconnecting must not remain an impossible drain recipient of a
// successor granted while its predecessor is being cleaned up.
{
  const f = fixture(), {next} = prepareSuccessor(f);
  f.coordinator.depart('B', '2');
  check(f.granted.length, 1, 'survivor successor granted once');
  check([...f.granted[0][1].expected], ['A'], 'departed viewer removed before reentrant admission');
  check(f.coordinator.pending.size, 0, 'no deferred successor remains');
  check(f.finalized, ['1'], 'only predecessor finalized before survivor drains');
  f.coordinator.drained(next, 'A');
  check(f.coordinator.resources.size, 0, 'survivor drain releases every claim');
  check(f.finalized, ['1', '2'], 'successor finalized without an offline receipt');
}

// A pending social interaction referencing the departed Sim must be canceled,
// rather than acquiring that destroyed Sim when another replica drains.
{
  const f = fixture(), {next} = prepareSuccessor(f, ['sim:1', 'sim:2']);
  f.coordinator.depart('B', '2');
  check(f.granted.length, 0, 'pending participant interaction never granted after departure');
  check(f.rejected, [['2', 'participant-disconnected']], 'pending participant receives group failure');
  check(f.finalized.filter(id => id === next.actor).length, 1, 'unstarted interaction finalized once');
  check(f.coordinator.pending.size, 0, 'participant departure removes pending root');
  check(f.coordinator.resources.size, 0, 'no resources retained for the destroyed Sim');
  check(f.coordinator.propose(next, ['sim:1', 'sim:2'], ['A']).granted, false, 'old pending command cannot be resurrected');
  check(f.granted.length, 0, 'retry does not resurrect a canceled group');
}

{
  const f = fixture(), {first, next} = prepareSuccessor(f);
  f.coordinator.depart('A', '1');
  check(f.rejected.some(([id, reason]) => id === next.actor && reason === 'source-disconnected'), true, 'departed author pending rejected');
  check(f.finalized.includes(next.actor), true, 'departed author pending finalized');
  check(f.coordinator.actions.get('1:1').finalized, false, 'live replica still has to drain active predecessor');
  f.coordinator.drained(first, 'B');
  check(f.coordinator.resources.size, 0, 'surviving replica cleanup releases active claims');
  check(f.coordinator.propose(next, ['sim:1'], ['A', 'B']).granted, false, 'departed source command remains terminal');
}

{
  const f = fixture(), ride = {...event(3), rideDriver: '2'};
  check(f.coordinator.propose(ride, ['sim:1'], ['A', 'B']).granted, true);
  f.coordinator.depart('B', '2');
  check(f.rejected, [['3', 'participant-disconnected']], 'driver loss stops the ride even without a driver claim');
  check(f.coordinator.propose(ride, ['sim:1'], ['A']).granted, false, 'stopped group cannot restart while waiting for its drain');
  f.coordinator.drained(ride, 'A');
  check(f.finalized, ['3']);
}

// Network retries preserve the original recipients. A queued interaction
// remains pending for the real duration of the action before it.
{
  const f = fixture(), {first, next} = prepareSuccessor(f);
  const waiting = f.coordinator.pending.get('1:2');
  f.advance(300000);
  check(f.coordinator.propose(next, ['sim:1'], ['A', 'B', 'new-session']).deferred, true, 'retry remains deferred');
  check(f.coordinator.pending.get('1:2'), waiting, 'retry keeps original queued proposal');
  check([...f.coordinator.pending.get('1:2').sessions], ['A', 'B'], 'retry cannot add a later connection as replica');
  f.coordinator.flush();
  check(f.rejected, [], 'active predecessor never expires a queued action');
  f.coordinator.drained(first, 'B');
  check(f.granted.map(([id]) => id), ['2'], 'queued action starts after both replicas drain');
  f.coordinator.drained(next, 'A'); f.coordinator.drained(next, 'B');
  check(f.coordinator.resources.size, 0, 'queued successor releases its resources after draining');
}

{
  const f = fixture(), {first, next} = prepareSuccessor(f);
  f.coordinator.lifecycle({...next, target: '4'});
  f.coordinator.lifecycle({...next, target: '4'});
  check(f.finalized, ['2'], 'duplicate pending cancellation finalizes once');
  check(f.coordinator.propose(next, ['sim:1'], ['A', 'B']).granted, false, 'user-canceled pending command cannot restart');
  f.coordinator.drained(first, 'B');
  check(f.granted.length, 0, 'canceled successor not granted after earlier root drains');
}

// Finalize/grant callbacks may synchronously drain a group and cancel another.
// A flush snapshot must not reapply a pending root removed by those callbacks.
{
  const f = fixture(), {first, next} = prepareSuccessor(f), third = event(3);
  check(f.coordinator.propose(third, ['sim:1'], ['A', 'B']).deferred, true, 'second successor also waits');
  f.coordinator.grant = (value, action) => {
    f.granted.push([value.actor, action]);
    if (value.actor !== next.actor) return;
    f.coordinator.lifecycle({...third, target: '4'});
    f.coordinator.drained(next, 'A'); f.coordinator.drained(next, 'B');
  };
  f.coordinator.drained(first, 'B');
  check(f.granted.map(([id]) => id), ['2'], 'reentrant cleanup never admits canceled successor');
  check(f.finalized.filter(id => id === '3').length, 1, 'reentrant canceled root finalized once');
  check(f.coordinator.pending.size, 0, 'reentrant flush leaves no deferred work');
  check(f.coordinator.resources.size, 0, 'reentrant flush leaves no phantom reservations');
}

{
  const f = fixture(), a = event(10), b = event(10, '2', 'B');
  check(f.coordinator.propose(a, ['sim:1', 'object:shared'], ['A', 'B']).granted, true, 'first independent author admitted');
  check(f.coordinator.propose(b, ['sim:2', 'object:other'], ['A', 'B']).granted, true, 'different object can run in parallel');
  const conflict = f.coordinator.propose(event(11, '2', 'B'), ['sim:2', 'object:shared'], ['A', 'B']);
  check(conflict.deferred, true, 'cross-author queued conflict waits for both occupied resources');
  check(f.coordinator.propose(a, ['sim:1', 'object:shared'], ['A', 'B']).existing, f.coordinator.actions.get('1:10'), 'active retry reuses original group');
  f.coordinator.drained(a, 'A');
  check(f.coordinator.resources.size, 4, 'one local receipt cannot release remote resources');
  f.coordinator.drained(a, 'B'); f.coordinator.drained(a, 'B');
  check(f.finalized, ['10'], 'duplicate final drain is idempotent');
  check(f.granted.length, 0, 'queued conflict waits for its own actor to drain too');
  check(f.coordinator.propose(a, ['sim:1'], ['A', 'B']).granted, false, 'finalized admitted root cannot restart');
  f.coordinator.drained(b, 'A'); f.coordinator.drained(b, 'B');
  check(f.granted.map(([id]) => id), ['11'], 'cross-author queued action is granted after conflicts drain');
  f.coordinator.drained(event(11, '2', 'B'), 'A'); f.coordinator.drained(event(11, '2', 'B'), 'B');
  check(f.coordinator.resources.size, 0, 'both independent groups release their own claims');
}

console.log(`Action coordinator robustness: ${checks} checks passed; departure, deferred recipients, cancellation, retries and reentrant finalization.`);
