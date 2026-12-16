// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.DiskSpooling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>The strict reader: what it accepts, and that it reports every mistake at once, with paths. And <c>AddPipelineHost</c> in a service collection.</summary>
public class PipelineHostConfigurationTests
{
	private static readonly string[] Only = ["only"];

	private static IConfiguration Config(params (string Key, string Value)[] values) =>
		new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

	[Test]
	public void NothingSetKeepsEveryDefault()
	{
		var read = PipelineHostConfiguration.Read(Config());
		var defaults = new PipelineHostOptions();
		read.ExportSlots.Should().Be(defaults.ExportSlots);
		read.ProcessSlots.Should().Be(defaults.ProcessSlots);
		read.DiskMaxBytes.Should().Be(defaults.DiskMaxBytes);
		read.Classes.Keys.Should().BeEquivalentTo(defaults.Classes.Keys);
	}

	[Test]
	public void ValuesOfEveryTypeAreRead()
	{
		var read = PipelineHostConfiguration.Read(Config(
			("ExportSlots", "7"), ("ProcessSlots", "3"), ("DiskMaxBytes", "123456789012"), ("SegmentBytes", "4096"),
			("MemoryMaxBytes", "1048576"), ("SpoolDirectory", "/var/spool/x"),
			("Classes:gold:Priority", "9"), ("Classes:gold:MaxConcurrency", "5"), ("Classes:gold:SpoolFullMode", "dropoldest"),
			("Classes:gold:MaxCpuCores", "1.5"), ("Classes:gold:CpuBurst", "00:00:02"), ("Classes:gold:MemoryWeight", "4"), ("Classes:gold:SpoolGuaranteeSegments", "6"), ("Classes:gold:SpoolWeight", "3")));
		read.ExportSlots.Should().Be(7);
		read.ProcessSlots.Should().Be(3);
		read.DiskMaxBytes.Should().Be(123456789012L);
		read.SegmentBytes.Should().Be(4096);
		read.MemoryMaxBytes.Should().Be(1048576);
		read.SpoolDirectory.Should().Be("/var/spool/x");
		var gold = read.Classes["gold"];
		gold.Priority.Should().Be(9);
		gold.MaxConcurrency.Should().Be(5);
		gold.SpoolFullMode.Should().Be(SpoolFullMode.DropOldest);
		gold.MaxCpuCores.Should().Be(1.5);
		gold.CpuBurst.Should().Be(TimeSpan.FromSeconds(2));
		gold.MemoryWeight.Should().Be(4);
		gold.SpoolGuaranteeSegments.Should().Be(6);
		gold.SpoolWeight.Should().Be(3);
	}

	[Test]
	public void ClassesInTheConfigurationReplaceTheDefaultOnes()
	{
		var read = PipelineHostConfiguration.Read(Config(("Classes:only:Priority", "1")));
		read.Classes.Keys.Should().BeEquivalentTo(Only);
	}

	[Test]
	public void AMisspelledKeyIsAnErrorWithItsPath()
	{
		var act = () => PipelineHostConfiguration.Read(Config(("ExportSlot", "7")));
		act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'ExportSlot' is not an option");
	}

	[Test]
	public void AMisspelledKeyInAClassIsAnErrorWithItsPath()
	{
		var act = () => PipelineHostConfiguration.Read(Config(("Classes:gold:MaxConcurency", "5")));
		act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Classes:gold:MaxConcurency' is not an option");
	}

	[Test]
	public void EveryMistakeIsReportedAtOnce()
	{
		var act = () => PipelineHostConfiguration.Read(Config(
			("ExportSlots", "many"), ("Nope", "1"), ("Classes:a:SpoolFullMode", "Sometimes"), ("Classes:a:CpuBurst", "soon"), ("Classes:a:Priority", "1.5")));
		var message = act.Should().Throw<InvalidOperationException>().Which.Message;
		message.Should().Contain("'ExportSlots' is 'many'");
		message.Should().Contain("'Nope' is not an option");
		message.Should().Contain("'Classes:a:SpoolFullMode' is 'Sometimes'").And.Contain("Wait");
		message.Should().Contain("'Classes:a:CpuBurst' is 'soon'");
		message.Should().Contain("'Classes:a:Priority' is '1.5'");
	}

	[Test]
	public void ANumberThatIsNotAMemberOfTheEnumIsAnError()
	{
		var act = () => PipelineHostConfiguration.Read(Config(("Classes:a:SpoolFullMode", "99")));
		act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Classes:a:SpoolFullMode' is '99'");
	}

	[Test]
	public void ASectionWhereAScalarIsExpectedIsAnError()
	{
		var act = () => PipelineHostConfiguration.Read(Config(("ExportSlots:inner", "1")));
		act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'ExportSlots' is a section");
	}

	[Test]
	public void NumbersAreReadWithTheInvariantCulture()
	{
		var old = Thread.CurrentThread.CurrentCulture;
		Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
		try
		{
			PipelineHostConfiguration.Read(Config(("Classes:a:MaxCpuCores", "1.5"))).Classes["a"].MaxCpuCores.Should().Be(1.5);
		}
		finally
		{
			Thread.CurrentThread.CurrentCulture = old;
		}
	}

	[Test]
	public void KeysAreCaseInsensitive() =>
		PipelineHostConfiguration.Read(Config(("exportslots", "11"), ("classes:A:priority", "2"))).ExportSlots.Should().Be(11);

	[Test]
	public async Task AddPipelineHostRegistersAHostThatRunsAsAHostedServiceOnTheClockInTheContainer()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? output = null;
		var services = new ServiceCollection()
			.AddSingleton<TimeProvider>(time)
			.AddPipelineHost(
				Config(("SpoolDirectory", dir.Path), ("ExportSlots", "4"), ("ProcessSlots", "4")),
				(builder, _) => builder.AddPipeline<Item, Item>("p", "normal", PipelineHostTests.KeepAll, p => p.AddOutput("out", PipelineHostTests.Direct(c => output = c))))
			.BuildServiceProvider();

		var hosted = services.GetServices<IHostedService>().ToArray();
		hosted.Should().ContainSingle().Which.Should().BeSameAs(services.GetRequiredService<PipelineHost>());
		var host = services.GetRequiredService<PipelineHost>();
		host.Options.ExportSlots.Should().Be(4);

		await host.StartAsync(CancellationToken.None);
		var pipeline = host.Get<Item, Item>("p");
		pipeline.TryWrite(new Item(1)).Should().BeTrue();
		await host.StopAsync(CancellationToken.None);
	}

	[Test]
	public void AnInvalidConfigurationFailsWhenTheHostIsFirstAskedFor()
	{
		var services = new ServiceCollection()
			.AddPipelineHost(Config(("ExportSlotz", "4")), (_, _) => { })
			.BuildServiceProvider();
		var act = () => services.GetRequiredService<PipelineHost>();
		act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'ExportSlotz' is not an option");
	}
}
