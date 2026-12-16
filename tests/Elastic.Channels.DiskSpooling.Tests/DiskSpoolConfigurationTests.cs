// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;

namespace Elastic.Channels.DiskSpooling.Tests;

public class DiskSpoolConfigurationTests
{
	private static IConfiguration Section(params (string Key, string Value)[] values) =>
		new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => $"Spool:{v.Key}", v => (string?)v.Value)).Build().GetSection("Spool");

	[Test]
	public void EveryKeyIsReadIntoTheOptions()
	{
		var options = DiskSpoolConfiguration.Read(
			Section(
				("Directory", "/var/spool/logs"),
				("SegmentMaxBytes", "1048576"),
				("MaxBytes", "8388608"),
				("MaxAge", "01:00:00"),
				("FullMode", "dropoldest"),
				("Durability", "OsBuffered"),
				("FsyncInterval", "00:00:03"),
				("CheckpointInterval", "00:00:02"),
				("CircuitThreshold", "5"),
				("CircuitBackoff", "00:00:04"),
				("CircuitBackoffMax", "00:10:00"),
				("DeadLetterOn", "Rejected, Expired"),
				("DeadLetterMaxBytes", "100000"),
				("BudgetGuarantee", "3"),
				("BudgetWeight", "2")
			)
		);

		options.Directory.Should().Be("/var/spool/logs");
		options.SegmentMaxBytes.Should().Be(1048576);
		options.MaxBytes.Should().Be(8388608);
		options.MaxAge.Should().Be(TimeSpan.FromHours(1));
		options.FullMode.Should().Be(SpoolFullMode.DropOldest);
		options.Durability.Should().Be(SpoolDurability.OsBuffered);
		options.FsyncInterval.Should().Be(TimeSpan.FromSeconds(3));
		options.CheckpointInterval.Should().Be(TimeSpan.FromSeconds(2));
		options.CircuitThreshold.Should().Be(5);
		options.CircuitBackoff.Should().Be(TimeSpan.FromSeconds(4));
		options.CircuitBackoffMax.Should().Be(TimeSpan.FromMinutes(10));
		options.DeadLetterOn.Should().Be(DeadLetterReason.Rejected | DeadLetterReason.Expired);
		options.DeadLetterMaxBytes.Should().Be(100000);
		options.BudgetGuarantee.Should().Be(3);
		options.BudgetWeight.Should().Be(2);
	}

	[Test]
	public void AnAbsentKeyLeavesTheOptionAsItWas()
	{
		var start = new DiskSpoolOptions { MaxBytes = 123456789, FullMode = SpoolFullMode.DropNewest };

		var options = DiskSpoolConfiguration.Read(Section(("Directory", "/x")), start);

		options.Should().BeSameAs(start);
		options.MaxBytes.Should().Be(123456789);
		options.FullMode.Should().Be(SpoolFullMode.DropNewest);
		options.MaxAge.Should().BeNull();
	}

	[Test]
	public void ADeadLetterListOfNoneTurnsTheQueueOff() =>
		DiskSpoolConfiguration.Read(Section(("DeadLetterOn", "None"))).DeadLetterOn.Should().Be(DeadLetterReason.None);

	[Test]
	public void AMisspelledKeyIsAnErrorThatNamesIt()
	{
		var read = () => DiskSpoolConfiguration.Read(Section(("MaxByte", "10")));

		read.Should().Throw<InvalidOperationException>().WithMessage("*MaxByte*");
	}

	[Test]
	[Arguments("MaxBytes", "lots")]
	[Arguments("MaxAge", "soon")]
	[Arguments("FullMode", "Sometimes")]
	[Arguments("Durability", "Always")]
	[Arguments("DeadLetterOn", "Rejected, Lost")]
	[Arguments("CircuitThreshold", "two")]
	public void AValueThatDoesNotParseNamesItsKey(string key, string value)
	{
		var read = () => DiskSpoolConfiguration.Read(Section((key, value)));

		read.Should().Throw<InvalidOperationException>().WithMessage($"*'{value}' for {key}*");
	}

	[Test]
	public void EveryKeyIsInTheListOfKeys() =>
		DiskSpoolConfiguration.Keys.Should().OnlyHaveUniqueItems().And.HaveCount(15);
}
