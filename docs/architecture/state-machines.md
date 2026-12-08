---
navigation_title: State machines
---

# State machines

Every part of the library that has a life of its own is written down as a state machine, and a test checks the implementation against it. Each machine is a specification in CsCheck: a transition system, the requirements it must meet on every reachable state, a proof that they hold, a check that the implementation takes every transition the model has, and a set of deliberate faults that the requirements must catch by name.

The diagrams below are generated from those specifications. A test compares each one with what its specification produces, so a diagram cannot drift from the code: when a machine changes, the test fails until the page is regenerated (`SNAPSHOT_ACCEPT=1 dotnet test --project tests/Elastic.Ingest.Elasticsearch.Tests -c Release`).

## Step plan

A [step plan](../concepts/steps.md) runs its steps in order and stops at the first failure. The model has one run index, so a step never runs twice and a plan that ended never runs again.

<!-- spec:step-plan -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Begin"| n1;
  n0 -->|"StepEnded, StepFailed"| n2;
  n0 -->|"Cancel"| n3;
  n0["Ready@0/Returned"];
  n1 -->|"Begin"| n4;
  n1 -->|"StepEnded"| n5;
  n1 -->|"StepFailed"| n6;
  n1 -->|"Cancel"| n3;
  n1["Running@0/Returned"];
  n2 -->|"Begin"| n1;
  n2 -->|"StepEnded, StepFailed"| n2;
  n2 -->|"Cancel"| n3;
  n2["Ready@0/InvalidOperation"];
  n3 -->|"Begin, StepEnded, StepFailed"| n7;
  n3 -->|"Cancel"| n3;
  n3["Cancelled@0/Returned"];
  n4 -->|"Begin"| n4;
  n4 -->|"StepEnded"| n5;
  n4 -->|"StepFailed"| n6;
  n4 -->|"Cancel"| n3;
  n4["Running@0/InvalidOperation"];
  n5 -->|"Begin"| n8;
  n5 -->|"StepEnded"| n9;
  n5 -->|"StepFailed"| n10;
  n5 -->|"Cancel"| n11;
  n5["Running@1/Returned"];
  n6 -->|"Begin, StepEnded, StepFailed"| n12;
  n6 -->|"Cancel"| n6;
  n6["Failed@0/Returned"];
  n7 -->|"Begin, StepEnded, StepFailed"| n7;
  n7 -->|"Cancel"| n3;
  n7["Cancelled@0/InvalidOperation"];
  n8 -->|"Begin"| n8;
  n8 -->|"StepEnded"| n9;
  n8 -->|"StepFailed"| n10;
  n8 -->|"Cancel"| n11;
  n8["Running@1/InvalidOperation"];
  n9 -->|"Begin"| n13;
  n9 -->|"StepEnded"| n14;
  n9 -->|"StepFailed"| n15;
  n9 -->|"Cancel"| n16;
  n9["Running@2/Returned"];
  n10 -->|"Begin, StepEnded, StepFailed"| n17;
  n10 -->|"Cancel"| n10;
  n10["Failed@1/Returned"];
  n11 -->|"Begin, StepEnded, StepFailed"| n18;
  n11 -->|"Cancel"| n11;
  n11["Cancelled@1/Returned"];
  n12 -->|"Begin, StepEnded, StepFailed"| n12;
  n12 -->|"Cancel"| n6;
  n12["Failed@0/InvalidOperation"];
  n13 -->|"Begin"| n13;
  n13 -->|"StepEnded"| n14;
  n13 -->|"StepFailed"| n15;
  n13 -->|"Cancel"| n16;
  n13["Running@2/InvalidOperation"];
  n14 -->|"Begin, StepEnded, StepFailed"| n19;
  n14 -->|"Cancel"| n14;
  n14["Completed@3/Returned"];
  n15 -->|"Begin, StepEnded, StepFailed"| n20;
  n15 -->|"Cancel"| n15;
  n15["Failed@2/Returned"];
  n16 -->|"Begin, StepEnded, StepFailed"| n21;
  n16 -->|"Cancel"| n16;
  n16["Cancelled@2/Returned"];
  n17 -->|"Begin, StepEnded, StepFailed"| n17;
  n17 -->|"Cancel"| n10;
  n17["Failed@1/InvalidOperation"];
  n18 -->|"Begin, StepEnded, StepFailed"| n18;
  n18 -->|"Cancel"| n11;
  n18["Cancelled@1/InvalidOperation"];
  n19 -->|"Begin, StepEnded, StepFailed"| n19;
  n19 -->|"Cancel"| n14;
  n19["Completed@3/InvalidOperation"];
  n20 -->|"Begin, StepEnded, StepFailed"| n20;
  n20 -->|"Cancel"| n15;
  n20["Failed@2/InvalidOperation"];
  n21 -->|"Begin, StepEnded, StepFailed"| n21;
  n21 -->|"Cancel"| n16;
  n21["Cancelled@2/InvalidOperation"];
  info["states: 22<br/>transitions: 88<br/>depth: 5<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:step-plan -->

| Requirement | Says |
|---|---|
| `STOPS-AT-FIRST-FAILURE` | After a failure no step runs. |
| `NO-STEP-RUNS-TWICE` | The step that runs only moves forward, one at a time. |
| `COMPLETED-IS-FINAL` | A plan that completed stays completed. |
| `CANCEL-IS-TERMINAL` | A cancelled plan stays cancelled. |
| `RUNS-ONCE` | A plan that ended does not run again. |

## Bootstrap gate

A channel bootstraps before its first export, unless its `BootstrapMethod` is `None`. The gate lets exactly one export run the bootstrap while the others wait. A bootstrap that the caller ran successfully with `BootstrapElasticsearchAsync` opens the gate at once, whatever it was doing: the exports go ahead without bootstrapping again, and a bootstrap that ends after that changes nothing.

<!-- spec:bootstrap-gate -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Arrive"| n1;
  n0 -->|"ExplicitSucceeds"| n2;
  n0["NotBootstrapped/Returned"];
  n1 -->|"Arrive"| n3;
  n1 -->|"BootstrapSucceeds, ExplicitSucceeds"| n2;
  n1 -->|"BootstrapFails"| n0;
  n1["Bootstrapping/Run"];
  n2 -->|"Arrive"| n4;
  n2 -->|"BootstrapSucceeds, BootstrapFails, ExplicitSucceeds"| n2;
  n2["Ready/Returned"];
  n3 -->|"Arrive"| n3;
  n3 -->|"BootstrapSucceeds, ExplicitSucceeds"| n2;
  n3 -->|"BootstrapFails"| n0;
  n3["Bootstrapping/Wait"];
  n4 -->|"Arrive"| n4;
  n4 -->|"BootstrapSucceeds, BootstrapFails, ExplicitSucceeds"| n2;
  n4["Ready/Proceed"];
  info["states: 5<br/>transitions: 18<br/>depth: 2<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:bootstrap-gate -->

| Requirement | Says |
|---|---|
| `NO-EXPORT-BEFORE-READY` | No export goes ahead before the bootstrap succeeded. |
| `ONE-BOOTSTRAP-AT-A-TIME` | An export that arrives while the bootstrap runs waits for it. |
| `READY-IS-FINAL` | Once the bootstrap succeeded the gate stays open. |
| `FAILURE-OPENS-A-RETRY` | A failed bootstrap leaves the gate where the next export runs it again. |
| `EXPLICIT-SUCCESS-OPENS-THE-GATE` | A bootstrap that the caller ran successfully opens the gate: the exports go ahead without bootstrapping again. |

## Sync orchestrator

An orchestrator is started once and completed once. A completion that fails before it changed the cluster starts over; one that fails after it is **interrupted**: writes are refused and the next `CompleteAsync` resumes at the first step that did not finish, because the steps that did (alias swaps, reindexes, deletes) are never repeated.

<!-- spec:orchestrator-lifecycle -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"BeginStart"| n1;
  n0 -->|"BeginComplete, Write"| n2;
  n0 -->|"Dispose"| n3;
  n0["NotStarted/Returned"];
  n1 -->|"BeginStart, BeginComplete, Write"| n4;
  n1 -->|"StartSucceeds"| n5;
  n1 -->|"StartThrows"| n6;
  n1 -->|"Dispose"| n7;
  n1["Starting/Returned"];
  n2 -->|"BeginStart"| n1;
  n2 -->|"BeginComplete, Write"| n2;
  n2 -->|"Dispose"| n3;
  n2["NotStarted/InvalidOperation"];
  n3 -->|"BeginStart"| n7;
  n3 -->|"BeginComplete"| n8;
  n3 -->|"Write"| n9;
  n3 -->|"Dispose"| n3;
  n3["NotStarted+disposed/Returned"];
  n4 -->|"BeginStart, BeginComplete, Write"| n4;
  n4 -->|"StartSucceeds"| n5;
  n4 -->|"StartThrows"| n6;
  n4 -->|"Dispose"| n7;
  n4["Starting/InvalidOperation"];
  n5 -->|"BeginStart"| n10;
  n5 -->|"BeginComplete"| n11;
  n5 -->|"Write"| n5;
  n5 -->|"Dispose"| n12;
  n5["Started/Returned"];
  n6 -->|"BeginStart, BeginComplete, Write"| n13;
  n6 -->|"Dispose"| n14;
  n6["Failed/Returned"];
  n7 -->|"BeginStart, Write"| n15;
  n7 -->|"StartSucceeds"| n12;
  n7 -->|"StartThrows"| n14;
  n7 -->|"BeginComplete"| n16;
  n7 -->|"Dispose"| n7;
  n7["Starting+disposed/Returned"];
  n8 -->|"BeginStart"| n7;
  n8 -->|"BeginComplete"| n8;
  n8 -->|"Write"| n9;
  n8 -->|"Dispose"| n3;
  n8["NotStarted+disposed/ObjectDisposed"];
  n9 -->|"BeginStart"| n7;
  n9 -->|"BeginComplete"| n8;
  n9 -->|"Write"| n9;
  n9 -->|"Dispose"| n3;
  n9["NotStarted+disposed/InvalidOperation"];
  n10 -->|"BeginStart"| n10;
  n10 -->|"BeginComplete"| n11;
  n10 -->|"Write"| n5;
  n10 -->|"Dispose"| n12;
  n10["Started/InvalidOperation"];
  n11 -->|"BeginStart, BeginComplete"| n17;
  n11 -->|"CompleteReturnsTrue"| n18;
  n11 -->|"CompleteReturnsFalse"| n5;
  n11 -->|"CompleteFailsAfterItChangedTheCluster"| n19;
  n11 -->|"Write"| n11;
  n11 -->|"Dispose"| n20;
  n11["Completing/Returned"];
  n12 -->|"BeginStart"| n21;
  n12 -->|"BeginComplete"| n22;
  n12 -->|"Write, Dispose"| n12;
  n12["Started+disposed/Returned"];
  n13 -->|"BeginStart, BeginComplete, Write"| n13;
  n13 -->|"Dispose"| n14;
  n13["Failed/InvalidOperation"];
  n14 -->|"BeginStart, Write"| n23;
  n14 -->|"BeginComplete"| n24;
  n14 -->|"Dispose"| n14;
  n14["Failed+disposed/Returned"];
  n15 -->|"BeginStart, Write"| n15;
  n15 -->|"StartSucceeds"| n12;
  n15 -->|"StartThrows"| n14;
  n15 -->|"BeginComplete"| n16;
  n15 -->|"Dispose"| n7;
  n15["Starting+disposed/InvalidOperation"];
  n16 -->|"BeginStart, Write"| n15;
  n16 -->|"StartSucceeds"| n12;
  n16 -->|"StartThrows"| n14;
  n16 -->|"BeginComplete"| n16;
  n16 -->|"Dispose"| n7;
  n16["Starting+disposed/ObjectDisposed"];
  n17 -->|"BeginStart, BeginComplete"| n17;
  n17 -->|"CompleteReturnsTrue"| n18;
  n17 -->|"CompleteReturnsFalse"| n5;
  n17 -->|"CompleteFailsAfterItChangedTheCluster"| n19;
  n17 -->|"Write"| n11;
  n17 -->|"Dispose"| n20;
  n17["Completing/InvalidOperation"];
  n18 -->|"BeginStart, BeginComplete"| n25;
  n18 -->|"Write"| n18;
  n18 -->|"Dispose"| n26;
  n18["Completed/Returned"];
  n19 -->|"BeginStart, Write"| n27;
  n19 -->|"BeginComplete"| n11;
  n19 -->|"Dispose"| n28;
  n19["Interrupted/Returned"];
  n20 -->|"BeginStart"| n29;
  n20 -->|"BeginComplete"| n30;
  n20 -->|"CompleteReturnsTrue"| n26;
  n20 -->|"CompleteReturnsFalse"| n12;
  n20 -->|"CompleteFailsAfterItChangedTheCluster"| n28;
  n20 -->|"Write, Dispose"| n20;
  n20["Completing+disposed/Returned"];
  n21 -->|"BeginStart"| n21;
  n21 -->|"BeginComplete"| n22;
  n21 -->|"Write, Dispose"| n12;
  n21["Started+disposed/InvalidOperation"];
  n22 -->|"BeginStart"| n21;
  n22 -->|"BeginComplete"| n22;
  n22 -->|"Write, Dispose"| n12;
  n22["Started+disposed/ObjectDisposed"];
  n23 -->|"BeginStart, Write"| n23;
  n23 -->|"BeginComplete"| n24;
  n23 -->|"Dispose"| n14;
  n23["Failed+disposed/InvalidOperation"];
  n24 -->|"BeginStart, Write"| n23;
  n24 -->|"BeginComplete"| n24;
  n24 -->|"Dispose"| n14;
  n24["Failed+disposed/ObjectDisposed"];
  n25 -->|"BeginStart, BeginComplete"| n25;
  n25 -->|"Write"| n18;
  n25 -->|"Dispose"| n26;
  n25["Completed/InvalidOperation"];
  n26 -->|"BeginStart"| n31;
  n26 -->|"BeginComplete"| n32;
  n26 -->|"Write, Dispose"| n26;
  n26["Completed+disposed/Returned"];
  n27 -->|"BeginStart, Write"| n27;
  n27 -->|"BeginComplete"| n11;
  n27 -->|"Dispose"| n28;
  n27["Interrupted/InvalidOperation"];
  n28 -->|"BeginStart, Write"| n33;
  n28 -->|"BeginComplete"| n34;
  n28 -->|"Dispose"| n28;
  n28["Interrupted+disposed/Returned"];
  n29 -->|"BeginStart"| n29;
  n29 -->|"BeginComplete"| n30;
  n29 -->|"CompleteReturnsTrue"| n26;
  n29 -->|"CompleteReturnsFalse"| n12;
  n29 -->|"CompleteFailsAfterItChangedTheCluster"| n28;
  n29 -->|"Write, Dispose"| n20;
  n29["Completing+disposed/InvalidOperation"];
  n30 -->|"BeginStart"| n29;
  n30 -->|"BeginComplete"| n30;
  n30 -->|"CompleteReturnsTrue"| n26;
  n30 -->|"CompleteReturnsFalse"| n12;
  n30 -->|"CompleteFailsAfterItChangedTheCluster"| n28;
  n30 -->|"Write, Dispose"| n20;
  n30["Completing+disposed/ObjectDisposed"];
  n31 -->|"BeginStart"| n31;
  n31 -->|"BeginComplete"| n32;
  n31 -->|"Write, Dispose"| n26;
  n31["Completed+disposed/InvalidOperation"];
  n32 -->|"BeginStart"| n31;
  n32 -->|"BeginComplete"| n32;
  n32 -->|"Write, Dispose"| n26;
  n32["Completed+disposed/ObjectDisposed"];
  n33 -->|"BeginStart, Write"| n33;
  n33 -->|"BeginComplete"| n34;
  n33 -->|"Dispose"| n28;
  n33["Interrupted+disposed/InvalidOperation"];
  n34 -->|"BeginStart, Write"| n33;
  n34 -->|"BeginComplete"| n34;
  n34 -->|"Dispose"| n28;
  n34["Interrupted+disposed/ObjectDisposed"];
  info["states: 35<br/>transitions: 165<br/>depth: 6<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:orchestrator-lifecycle -->

| Requirement | Says |
|---|---|
| `COMPLETED-IS-FINAL` | After a completion succeeded the documents of the run are final. |
| `INTERRUPTED-ONLY-RESUMES` | An interrupted completion leaves that state only by resuming. |
| `NO-WRITE-AFTER-COMMIT` | Once a completion changed the cluster, writes are refused until it is resumed. |
| `FAILED-IS-FINAL` | A start that failed is final: the channels are gone. |
| `START-ONCE` | `StartAsync` runs once. |
| `DISPOSED-NEVER-COMPLETES` | A disposed orchestrator never reaches the cluster. |

## Rollover backfills

When a delta run rolls an index over, the write alias has the old index and the new one until the old one is reindexed into the new one. Each of those backfills is pending, then backfilling, then swapped: the write alias moves off the old index. They run one at a time in the order they were found, and documents are refused until every one has swapped. A backfill that is cancelled or fails is pending again; a restart finds the ones that did not swap again.

<!-- spec:rollover-backfills -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Begin"| n1;
  n0 -->|"Restart"| n0;
  n0["Pending/Pending"];
  n1 -->|"Begin"| n1;
  n1 -->|"SwapPrimary"| n2;
  n1 -->|"AbandonPrimary, Restart"| n0;
  n1["Backfilling/Pending"];
  n2 -->|"Begin"| n3;
  n2 -->|"Restart"| n2;
  n2["Swapped/Pending"];
  n3 -->|"Begin"| n3;
  n3 -->|"SwapSecondary"| n4;
  n3 -->|"AbandonSecondary, Restart"| n2;
  n3["Swapped/Backfilling"];
  n4 -->|"Begin, Restart"| n4;
  n4["Swapped/Swapped"];
  info["states: 5<br/>transitions: 14<br/>depth: 4<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:rollover-backfills -->

| Requirement | Says |
|---|---|
| `SWAP-ONLY-AFTER-BACKFILL` | The write alias moves off the old index only after its backfill ran. |
| `SWAPPED-IS-FINAL` | A swapped backfill is not run again: the alias no longer has the old index. |
| `ONE-AT-A-TIME` | Backfills run one at a time. |
| `IN-ORDER` | Backfills run in the order they were detected. |
| `CANCELLED-BACKFILL-STAYS-PENDING` | A backfill that was cancelled or failed is pending again, not swapped. |
| `RESTART-REDETECTS-PENDING` | A restart finds the backfills that did not swap pending again, and the swapped ones stay swapped. |

## Server task polling

A reindex is polled on the reindex management API (`GET _reindex/{task}`) first. When that does not answer, because the cluster is older or the task is only known to the task API, the poll falls back to `GET _tasks/{task}`, and it stays there: the two answer in different shapes. A poll that says the task completed ends the polling. The monitors poll on the `TimeProvider`, so a test advances them with a fake clock.

<!-- spec:task-poll -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"ReindexApiAnswers"| n0;
  n0 -->|"TaskApiAnswers"| n1;
  n0 -->|"ReindexApiAnswersCompleted, TaskApiAnswersCompleted"| n2;
  n0["ReindexApi"];
  n1 -->|"ReindexApiAnswers, TaskApiAnswers"| n1;
  n1 -->|"ReindexApiAnswersCompleted, TaskApiAnswersCompleted"| n2;
  n1["TaskApi"];
  n2["Completed"];
  class n2 deadlock;
  info["states: 3<br/>transitions: 8<br/>depth: 1<br/>terminal: 0<br/>deadlock: 1"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:task-poll -->

| Requirement | Says |
|---|---|
| `FALLBACK-IS-STICKY` | Once the reindex API did not answer, the task API is asked for the rest of the task. |
| `COMPLETED-IS-FINAL` | A completed task is not polled again. |
| `COMPLETION-ENDS-POLLING` | A poll that says the task completed ends the polling, whichever API answered. |

## Decisions that are not machines

Two rules are pure functions with an exhaustive truth table instead of states:

- `SyncModeDecision` picks Reindex or Multiplex from three facts the start found. A live secondary that was not rebuilt is reindexed, whatever the primary did; everything else is written to both.
- `ChunkRule` decides what the AI enrichment does with a chunk whose completion failed: split it, give up at the minimum size, or fail it. Retries are bounded by depth and every split shrinks, so they end without losing a document.
