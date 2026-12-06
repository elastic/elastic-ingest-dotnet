---
navigation_title: Adaptive concurrency
---

# Adaptive concurrency

The number of exports a channel runs at once is fixed by `ExportMaxConcurrency`. Against a server that is busy, a fixed number is either too low for an idle cluster or too high for a loaded one, and [the measurements](complexity-findings.md#export-concurrency) show no number is right for both. `AdaptiveConcurrency` lets the channel back off while the server pushes back and recover when it stops. It is on by default; set `BufferOptions.AdaptiveConcurrency` to `null` to keep the number fixed.

```csharp
var options = new IngestChannelOptions<Doc>(transport, ctx)
{
    BufferOptions =
    {
        ExportMaxConcurrency = 32,                         // the ceiling
        AdaptiveConcurrency = new AdaptiveConcurrency { Min = 2 }
    }
};
```

The channel starts at its ceiling, so with no push back it runs exactly as many exports as it would without it. `channel.ExportConcurrencyTarget` reads the limit now.

## What pushes back

An export pushes back when it **throws**, or when the channel's `RetryBuffer` selects items to try again: for Elasticsearch a 429, or a 5xx the retry policy picks up. An export that comes back with nothing to retry is *clean*. Each attempt of an export, including a retry, is one observation.

## The rule

The state is three values: the `Target`, the number of `CleanStreak` observations since the last change, and when the limit last went down (`LastDecrease`). The rule is a function of the state, one observation and the time, with no other input (`AdaptiveRule.Next`), and the only mutable state is that value, behind one lock.

| Observation | Condition | Next state |
|---|---|---|
| clean | the streak with this one reaches `IncreaseAfter` | `Target + 1`, at most the ceiling; the streak is `0` |
| clean | otherwise | the streak is one more |
| push back | `LastDecrease` is set and less than `DecreaseCooldown` ago | nothing changes but the streak, which is `0` |
| push back | otherwise | `Target` becomes `max(Min, floor(Target x DecreaseFactor))`, which is below `Target` because the factor is below one; the streak is `0`; `LastDecrease` is now |

```mermaid
stateDiagram-v2
    [*] --> AtCeiling: Target = ceiling
    AtCeiling --> Reduced: push back, cooldown over
    Reduced --> Reduced: push back, cooldown over, Target above Min
    Reduced --> Reduced: IncreaseAfter clean in a row, Target below ceiling
    Reduced --> AtCeiling: IncreaseAfter clean in a row, reaching the ceiling
    AtCeiling --> AtCeiling: clean, or push back inside the cooldown
    Reduced --> Reduced: push back inside the cooldown
```

### Invariants

1. `Min <= Target <= ceiling` after every observation.
2. A push back never raises the target and a clean export never lowers it.
3. Two decreases are at least `DecreaseCooldown` apart.
4. The target goes up only by one, and only on the `IncreaseAfter`-th clean observation in a row. A push back, or an increase, starts the count again.
5. Clean exports for long enough bring the target to the ceiling. Push backs, each after the cooldown, bring it to `Min`.
6. The same state, observation and time always give the same next state.

## In the channel

The channel's outbound loop starts an export only while fewer exports run than the target (**invariant 7**): the number running, the new one included, is at most the target when it starts. An export that is already running is not stopped when the target goes down; the loop waits for enough of them to finish. Without `AdaptiveConcurrency` the loop is unchanged.

The target is the ceiling at the start, and it is `MaxConcurrency`, not an option, so raising what the channel may use is done with `ExportMaxConcurrency`. `Min` must be between `1` and that ceiling, `DecreaseFactor` between `0` and `1` (exclusive), `IncreaseAfter` at least `1`, `DecreaseCooldown` not negative; the channel throws when it is created otherwise.

Time comes from `BufferOptions.TimeProvider`, so tests drive the cooldown with a fake clock.

## With a shared limit

Adaptive concurrency limits one channel by what the server says. A [shared limit](export-concurrency.md) across channels is a separate, independent gate: the channel starts an export when both allow it.
