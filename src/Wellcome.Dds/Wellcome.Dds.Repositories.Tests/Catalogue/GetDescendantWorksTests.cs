using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.Common;
using Wellcome.Dds.Repositories.Catalogue;
using Xunit;

namespace Wellcome.Dds.Repositories.Tests.Catalogue
{
    public class GetDescendantWorksTests
    {
        private class PagedHandler : HttpMessageHandler
        {
            private readonly int totalPages;
            private readonly HttpStatusCode statusCode;
            public List<string> Queries { get; } = new();

            public PagedHandler(int totalPages, HttpStatusCode statusCode = HttpStatusCode.OK)
            {
                this.totalPages = totalPages;
                this.statusCode = statusCode;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Queries.Add(request.RequestUri!.Query);
                return Task.FromResult(new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(
                        $"{{\"totalPages\":{totalPages},\"results\":[{{\"id\":\"work{Queries.Count}\"}}]}}",
                        System.Text.Encoding.UTF8, "application/json")
                });
            }
        }

        private static WellcomeCollectionCatalogue MakeCatalogue(HttpMessageHandler handler) => new(
            Options.Create(new DdsOptions { ApiWorkTemplate = "https://test.api/works" }),
            new HttpClient(handler),
            new NullLogger<WellcomeCollectionCatalogue>());

        [Fact]
        public async Task Fetches_Every_Page_Once()
        {
            var handler = new PagedHandler(3);

            var works = await MakeCatalogue(handler).GetDescendantWorks("abc", 10, CancellationToken.None);

            works.Select(w => w.Id).Should().Equal("work1", "work2", "work3");
            handler.Queries.Should().HaveCount(3).And.OnlyContain(q => q.Contains("partOf=abc"));
            handler.Queries.Select(q => q.Split("&page=").Last()).Should().Equal("1", "2", "3");
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 1)]
        public async Task Stops_After_One_Page(int totalPages, int expectedRequests)
        {
            var handler = new PagedHandler(totalPages);

            await MakeCatalogue(handler).GetDescendantWorks("abc", 10, CancellationToken.None);

            handler.Queries.Should().HaveCount(expectedRequests);
        }

        [Fact]
        public async Task Too_Many_Pages_Returns_Nothing_After_One_Request()
        {
            var handler = new PagedHandler(11);

            var works = await MakeCatalogue(handler).GetDescendantWorks("abc", 10, CancellationToken.None);

            works.Should().BeEmpty();
            handler.Queries.Should().ContainSingle();
        }

        [Fact]
        public async Task Failure_Is_Thrown_Without_Retrying()
        {
            var handler = new PagedHandler(3, HttpStatusCode.InternalServerError);

            Func<Task> act = () => MakeCatalogue(handler).GetDescendantWorks("abc", 10, CancellationToken.None);

            await act.Should().ThrowAsync<HttpRequestException>();
            handler.Queries.Should().ContainSingle();
        }
    }
}
