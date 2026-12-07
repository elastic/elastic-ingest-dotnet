// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Channels;

/// <summary>
/// Lets a channel export fewer buffers at a time while the server pushes back, and more again when it stops. The ceiling is the channel's
/// <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.MaxConcurrency"/>; set <see cref="BufferOptions.ExportMaxConcurrency"/> to raise it.
/// <para>An export <em>pushes back</em> when it throws, or when the channel's <c>RetryBuffer</c> selects items to try again, which for Elasticsearch is a
/// 429 or a 5xx. The rule is additive increase, multiplicative decrease, and is specified in the documentation
/// (<c>architecture/adaptive-concurrency</c>). On by default; set <see cref="BufferOptions.AdaptiveConcurrency"/> to <c>null</c> to keep the concurrency fixed.</para>
/// </summary>
public sealed class AdaptiveConcurrency
{
	/// <summary>The fewest exports that run at the same time. Defaults to <c>1</c>.</summary>
	public int Min { get; set; } = 1;

	/// <summary>The share of the current limit that is kept after a push back, greater than <c>0</c> and less than <c>1</c>. Defaults to <c>0.5</c>.</summary>
	public double DecreaseFactor { get; set; } = 0.5;

	/// <summary>The number of exports in a row without push back after which the limit goes up by one. Defaults to <c>10</c>.</summary>
	public int IncreaseAfter { get; set; } = 10;

	/// <summary>
	/// The least time between two decreases. A burst of failures that come from one overload lowers the limit once, not once per failed export.
	/// Defaults to one second.
	/// </summary>
	public TimeSpan DecreaseCooldown { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>What <see cref="AdaptiveConcurrency"/> remembers: the limit, the clean exports since the last change, and when the limit last went down.</summary>
internal readonly struct AdaptiveState(int target, int cleanStreak, TimeSpan? lastDecrease)
{
	public int Target { get; } = target;
	public int CleanStreak { get; } = cleanStreak;
	public TimeSpan? LastDecrease { get; } = lastDecrease;
}

/// <summary>The rule, as a function with no state of its own: the same state and observation always give the same next state.</summary>
internal static class AdaptiveRule
{
	public static AdaptiveState Next(
		AdaptiveState state,
		bool pushedBack,
		TimeSpan now,
		int min,
		int ceiling,
		double decreaseFactor,
		int increaseAfter,
		TimeSpan cooldown
	)
	{
		if (pushedBack)
		{
			// the streak is over, whether or not the limit may go down now
			if (state.LastDecrease is { } last && now - last < cooldown)
				return new AdaptiveState(state.Target, 0, state.LastDecrease);
			// the factor is below one, so the product rounds down to at least one less than the target
			var lowered = Math.Max(min, (int)(state.Target * decreaseFactor));
			return new AdaptiveState(lowered, 0, now);
		}

		var streak = state.CleanStreak + 1;
		return streak >= increaseAfter
			? new AdaptiveState(Math.Min(ceiling, state.Target + 1), 0, state.LastDecrease)
			: new AdaptiveState(state.Target, streak, state.LastDecrease);
	}
}

/// <summary>Applies <see cref="AdaptiveRule"/> to what exports report. The only state is <see cref="AdaptiveState"/>, behind one lock.</summary>
internal sealed class AdaptiveController
{
	private readonly LockObject _gate = new();
	private readonly AdaptiveConcurrency _options;
	private readonly int _ceiling;
	private AdaptiveState _state;
	private volatile int _target;

	public AdaptiveController(AdaptiveConcurrency options, int ceiling)
	{
		Validate(options, ceiling);
		_options = options;
		_ceiling = ceiling;
		_state = new AdaptiveState(ceiling, 0, null);
		_target = ceiling;
	}

	/// <summary>The number of exports that may run at the same time now.</summary>
	public int Target => _target;

	/// <returns>The target before and after this observation.</returns>
	public (int Before, int After) Observe(bool pushedBack, TimeSpan now)
	{
		lock (_gate)
		{
			var before = _state.Target;
			_state = AdaptiveRule.Next(
				_state,
				pushedBack,
				now,
				_options.Min,
				_ceiling,
				_options.DecreaseFactor,
				_options.IncreaseAfter,
				_options.DecreaseCooldown
			);
			_target = _state.Target;
			return (before, _state.Target);
		}
	}

	private static void Validate(AdaptiveConcurrency options, int ceiling)
	{
		if (options.Min < 1 || options.Min > ceiling)
			throw new ArgumentOutOfRangeException(
				nameof(options),
				options.Min,
				$"AdaptiveConcurrency.Min must be between 1 and the concurrency of the channel, {ceiling}."
			);
		if (!(options.DecreaseFactor > 0 && options.DecreaseFactor < 1))
			throw new ArgumentOutOfRangeException(
				nameof(options),
				options.DecreaseFactor,
				"AdaptiveConcurrency.DecreaseFactor must be greater than 0 and less than 1."
			);
		if (options.IncreaseAfter < 1)
			throw new ArgumentOutOfRangeException(nameof(options), options.IncreaseAfter, "AdaptiveConcurrency.IncreaseAfter must be at least 1.");
		if (options.DecreaseCooldown < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(options), options.DecreaseCooldown, "AdaptiveConcurrency.DecreaseCooldown cannot be negative.");
	}
}
