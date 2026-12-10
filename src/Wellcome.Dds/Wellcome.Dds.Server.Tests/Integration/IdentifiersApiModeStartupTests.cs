using System;
using System.Collections.Generic;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Wellcome.Dds.Server.Tests.Integration
{
    /// <summary>
    /// Dds:IdentifiersApiMode is read by the workflow processor only, but every application binds the
    /// Dds options. A bad value must stop an application when it starts, where a deploy will notice,
    /// and not at each request.
    /// </summary>
    public class IdentifiersApiModeStartupTests
    {
        private static Action StartingWith(string mode) => () =>
        {
            using var factory = new DdsServerAppFactory().WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, conf) => conf.AddInMemoryCollection(
                    new Dictionary<string, string> { ["Dds:IdentifiersApiMode"] = mode })));
            using var client = factory.CreateClient();
        };

        [Theory]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("write")]
        [InlineData("Shadoww")]
        [InlineData("2")]
        [InlineData("-1")]
        public void The_Server_Does_Not_Start_With_A_Value_That_Is_Not_A_Mode(string mode)
        {
            StartingWith(mode).Should().Throw<Exception>().Where(ex => ex.ToString().Contains("IdentifiersApiMode"));
        }

        [Theory]
        [InlineData("Off")]
        [InlineData("off")]
        [InlineData("Shadow")]
        [InlineData("SHADOW")]
        public void The_Server_Starts_With_Either_Mode_In_Any_Case(string mode)
        {
            StartingWith(mode).Should().NotThrow();
        }

        [Fact]
        public void The_Server_Starts_When_The_Mode_Is_Not_Set()
        {
            Action starting = () =>
            {
                using var factory = new DdsServerAppFactory();
                using var client = factory.CreateClient();
            };
            starting.Should().NotThrow();
        }
    }
}
