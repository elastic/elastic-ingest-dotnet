// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Channels.DiskSpooling;

/// <summary>
/// The circuit of the spool reader, as a state machine with no other state: Closed leases batches, and opens after
/// <c>threshold</c> whole-request failures in a row; Open leases nothing until its backoff has passed; HalfOpen lets one probe
/// through, and closes when it succeeds or opens again, with a longer backoff, when it fails. The caller holds the lock.
/// </summary>
internal sealed class ReaderCircuit
{
	private readonly int _threshold;
	private readonly TimeSpan _backoff;
	private readonly TimeSpan _backoffMax;
	private TimeSpan _current;
	private int _failures;
	private bool _probeOut;

	public ReaderCircuit(int threshold, TimeSpan backoff, TimeSpan backoffMax)
	{
		_threshold = threshold;
		_backoff = backoff;
		_backoffMax = backoffMax;
		_current = backoff;
	}

	public CircuitState State { get; private set; }

	/// <summary>When an open circuit lets a probe through.</summary>
	public DateTimeOffset OpenUntil { get; private set; }

	public enum Decision
	{
		Lease,
		Probe,
		Wait,
		Blocked
	}

	/// <summary>What the reader may do now. <see cref="Decision.Wait"/> until <see cref="OpenUntil"/>, <see cref="Decision.Blocked"/> until a probe ended.</summary>
	public Decision Next(DateTimeOffset now)
	{
		if (State == CircuitState.Closed)
			return Decision.Lease;
		if (State == CircuitState.Open)
		{
			if (now < OpenUntil)
				return Decision.Wait;
			State = CircuitState.HalfOpen;
		}
		return _probeOut ? Decision.Blocked : Decision.Probe;
	}

	public void Leased(bool probe)
	{
		if (probe)
			_probeOut = true;
	}

	/// <summary>A batch ended. <paramref name="requestFailed"/> is whether the request as a whole failed.</summary>
	public void Completed(bool probe, bool requestFailed, DateTimeOffset now)
	{
		if (probe)
		{
			_probeOut = false;
			if (requestFailed)
				Open(now, grow: true);
			else
				Close();
			return;
		}
		if (State != CircuitState.Closed)
			return;
		if (!requestFailed)
		{
			_failures = 0;
			return;
		}
		if (++_failures >= _threshold)
			Open(now, grow: false);
	}

	/// <summary>A lease was given back without an end. A probe that failed opens the circuit again; a probe that was only cancelled can be tried again.</summary>
	public void Released(bool probe, bool requestFailed, DateTimeOffset now)
	{
		if (probe)
		{
			_probeOut = false;
			if (requestFailed)
				Open(now, grow: true);
			return;
		}
		if (requestFailed && State == CircuitState.Closed && ++_failures >= _threshold)
			Open(now, grow: false);
	}

	private void Open(DateTimeOffset now, bool grow)
	{
		if (grow)
			_current = TimeSpan.FromTicks(Math.Min(_current.Ticks * 2, _backoffMax.Ticks));
		State = CircuitState.Open;
		OpenUntil = now + _current;
		_failures = 0;
	}

	private void Close()
	{
		State = CircuitState.Closed;
		_current = _backoff;
		_failures = 0;
	}
}
