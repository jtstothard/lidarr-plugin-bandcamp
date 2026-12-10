using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Moq;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Http.Bandcamp;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Download.Clients.Bandcamp
{
    public class BandcampApiClientFixture
    {
        private readonly Mock<IHttpClient> _innerHttpClientMock;
        private readonly BandcampHttpClient _bandcampHttpClient;
        private readonly Logger _logger;

        public BandcampApiClientFixture()
        {
            _innerHttpClientMock = new Mock<IHttpClient>();
            _logger = LogManager.GetCurrentClassLogger();
            _bandcampHttpClient = new BandcampHttpClient(_innerHttpClientMock.Object, _logger);
        }

        /// <summary>
        /// Creates a BandcampApiClient with a real BandcampHttpClient backed by a mocked IHttpClient.
        /// </summary>
        private BandcampApiClient CreateClient()
        {
            return new BandcampApiClient(_bandcampHttpClient, _logger);
        }

        /// <summary>
        /// Creates an HttpResponse with string content for simulating Bandcamp page responses.
        /// </summary>
        private static HttpResponse CreateStringResponse(string content, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            var request = new HttpRequest("https://bandcamp.com");
            return new HttpResponse(request, new HttpHeader(), content, statusCode);
        }

        /// <summary>
        /// Sets up the mock IHttpClient to return the given response for any GetAsync call.
        /// </summary>
        private void SetupGetAsync(HttpResponse response)
        {
            _innerHttpClientMock
                .Setup(c => c.GetAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync(response);

            _innerHttpClientMock
                .Setup(c => c.ExecuteAsync(It.Is<HttpRequest>(r => r.Method == System.Net.Http.HttpMethod.Get)))
                .ReturnsAsync(response);
        }

        /// <summary>
        /// Sets up the mock IHttpClient to return the given response for any ExecuteAsync call.
        /// </summary>
        private void SetupExecuteAsync(HttpResponse response)
        {
            _innerHttpClientMock
                .Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync(response);
        }

        [Fact]
        public async Task ResolveFanIdAsync_TransportFailure_DoesNotReportSignedOutToLegacyCallers()
        {
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ThrowsAsync(new System.Net.Http.HttpRequestException("simulated outage"));
            var ex = await Assert.ThrowsAsync<DownloadException>(() => CreateClient().ResolveFanIdAsync("identity=prior"));
            Assert.Contains("availability", ex.Message);
        }

        #region ResolveFanIdAsync Tests

        [Fact]
        public async Task ResolveFanIdAsync_ValidPagedata_ReturnsFanId()
        {
            // Arrange — simulate a Bandcamp homepage with data-blob containing fanId
            var html = @"<html><head></head><body>
                <div id=""HomepageApp"" data-blob=""{&quot;pageContext&quot;:{&quot;identity&quot;:{&quot;fanId&quot;:12345678,&quot;isLoggedIn&quot;:true}}}""></div>
                </body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var fanId = await client.ResolveFanIdAsync("identity=testcookie");

            // Assert
            Assert.NotNull(fanId);
            Assert.Equal(12345678, fanId.Value);
        }

        [Fact]
        public async Task ResolveFanIdAsync_NoFanIdInPage_ReturnsNull()
        {
            // Arrange — page without fan_id (e.g., not logged in)
            var html = @"
                <html><head>
                <script type=""text/javascript"">
                var pagedata = {
                    ""some_other_data"": ""value""
                };
                </script>
                </head><body></body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var fanId = await client.ResolveFanIdAsync("identity=testcookie");

            // Assert
            Assert.Null(fanId);
        }

        [Fact]
        public async Task ResolveFanIdAsync_EmptyPage_ReturnsNull()
        {
            // Arrange — empty response
            SetupGetAsync(CreateStringResponse(""));
            var client = CreateClient();

            // Act
            var fanId = await client.ResolveFanIdAsync("identity=testcookie");

            // Assert
            Assert.Null(fanId);
        }

        [Fact]
        public async Task ResolveFanIdAsync_LargeFanId_ParsesCorrectly()
        {
            // Arrange — very large fan_id (64-bit) in data-blob format
            var html = @"<html><head></head><body>
                <div id=""HomepageApp"" data-blob=""{&quot;pageContext&quot;:{&quot;identity&quot;:{&quot;fanId&quot;:9999999999999,&quot;isLoggedIn&quot;:true}}}""></div>
                </body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var fanId = await client.ResolveFanIdAsync("identity=testcookie");

            // Assert
            Assert.NotNull(fanId);
            Assert.Equal(9999999999999, fanId.Value);
        }

        #endregion

        #region GetDownloadPageDataAsync Tests (Pagedata Extraction)

        [Fact]
        public async Task GetAlbumDurationSecondsAsync_DataTralbum_ReturnsSummedDurations()
        {
            // Arrange
            var html = @"<html><body><script data-tralbum=""{&quot;trackinfo&quot;:[{&quot;duration&quot;:113.078},{&quot;duration&quot;:87.1942},{&quot;duration&quot;:41.3711}]}""></script></body></html>";
            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var duration = await client.GetAlbumDurationSecondsAsync("identity=testcookie", "https://fresh.bandcamp.com/album/fresh");

            // Assert
            Assert.NotNull(duration);
            Assert.InRange(duration!.Value, 241.64, 241.65);
        }

        [Fact]
        public async Task GetDownloadPageDataAsync_ValidPagedata_ReturnsDownloadItems()
        {
            // Arrange — simulate a download page with data-blob containing download URLs
            var downloadUrl = "https://bandcamp.com/statdownload/album/12345?sig=abc123&token=xyz";
            var html = $@"
                <html><body>
                <div id=""pagedata"" data-blob=""{{&quot;digital_items&quot;:[{{&quot;item_id&quot;:99999,&quot;item_type&quot;:&quot;album&quot;,&quot;title&quot;:&quot;Test Album&quot;,&quot;downloads&quot;:{{&quot;flac&quot;:{{&quot;url&quot;:&quot;{downloadUrl}&quot;,&quot;size_mb&quot;:&quot;150MB&quot;}},&quot;mp3-v0&quot;:{{&quot;url&quot;:&quot;https://bandcamp.com/statdownload/album/12345?sig=mp3sig&quot;,&quot;size_mb&quot;:&quot;50.5MB&quot;}}}}}}]}}""></div>
                </body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var result = await client.GetDownloadPageDataAsync("identity=testcookie", "https://bandcamp.com/download?type=album&id=12345");

            // Assert
            Assert.NotNull(result);
            Assert.Single(result.DownloadItems);

            var item = result.DownloadItems[0];
            Assert.Equal(99999, item.ItemId);
            Assert.Equal("album", item.ItemType);
            Assert.Equal("Test Album", item.Title);
            Assert.True(item.DownloadUrls.ContainsKey("flac"));
            Assert.Equal(downloadUrl, item.DownloadUrls["flac"]);
            Assert.True(item.DownloadSizes.ContainsKey("flac"));
            Assert.Equal(150L * 1024 * 1024, item.DownloadSizes["flac"]);
            Assert.True(item.DownloadUrls.ContainsKey("mp3-v0"));
            Assert.True(item.DownloadSizes.ContainsKey("mp3-v0"));
            Assert.Equal((long)(50.5 * 1024 * 1024), item.DownloadSizes["mp3-v0"]);
        }

        [Fact]
        public async Task GetDownloadPageDataAsync_NoPagedata_ReturnsNull()
        {
            // Arrange — page without pagedata script block
            var html = @"<html><body><p>Download page</p></body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var result = await client.GetDownloadPageDataAsync("identity=testcookie", "https://bandcamp.com/download?type=album&id=12345");

            // Assert
            Assert.Null(result);
        }

        [Fact]
        public async Task GetDownloadPageDataAsync_MultipleDownloadItems_ParsesAll()
        {
            // Arrange — page with multiple download items (e.g., album + bonus track)
            var html = @"
                <html><head>
                <script type=""text/javascript"">
                var pagedata = {
                    ""download_items"": [
                        {
                            ""item_id"": 111,
                            ""item_type"": ""album"",
                            ""title"": ""Main Album"",
                            ""downloads"": {
                                ""flac"": { ""url"": ""https://example.com/album.flac.zip"" }
                            }
                        },
                        {
                            ""item_id"": 222,
                            ""item_type"": ""track"",
                            ""title"": ""Bonus Track"",
                            ""downloads"": {
                                ""flac"": { ""url"": ""https://example.com/bonus.flac"" }
                            }
                        }
                    ]
                };
                </script>
                </head><body></body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var result = await client.GetDownloadPageDataAsync("identity=testcookie", "https://bandcamp.com/download?type=album&id=111");

            // Assert
            Assert.NotNull(result);
            Assert.Equal(2, result.DownloadItems.Count);
            Assert.Equal("Main Album", result.DownloadItems[0].Title);
            Assert.Equal("Bonus Track", result.DownloadItems[1].Title);
            Assert.Equal("album", result.DownloadItems[0].ItemType);
            Assert.Equal("track", result.DownloadItems[1].ItemType);
        }

        [Fact]
        public async Task GetDownloadPageDataAsync_RootDownloadUrl_Parsed()
        {
            // Arrange — page with a root-level download_url
            var html = @"
                <html><head>
                <script type=""text/javascript"">
                var pagedata = {
                    ""download_url"": ""https://bandcamp.com/download direct"",
                    ""download_items"": []
                };
                </script>
                </head><body></body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var result = await client.GetDownloadPageDataAsync("identity=testcookie", "https://bandcamp.com/download?type=album&id=1");

            // Assert
            Assert.NotNull(result);
            Assert.Equal("https://bandcamp.com/download direct", result.DownloadUrl);
            Assert.Empty(result.DownloadItems);
        }

        [Fact]
        public async Task GetDownloadPageDataAsync_MalformedPagedata_ReturnsNull()
        {
            // Arrange — pagedata block with invalid JSON
            var html = @"
                <html><head>
                <script type=""text/javascript"">
                var pagedata = {this is not valid json!!!;
                </script>
                </head><body></body></html>";

            SetupGetAsync(CreateStringResponse(html));
            var client = CreateClient();

            // Act
            var result = await client.GetDownloadPageDataAsync("identity=testcookie", "https://bandcamp.com/download?type=album&id=1");

            // Assert — gracefully returns null on parse failure
            Assert.Null(result);
        }

        #endregion

        #region ResolveStatdownloadUrlAsync Tests

        [Theory]
        [InlineData("https://popplers5.bandcamp.com/download/album?sig=a%2Fb%2Bc%3D&opaque=%2f", "https://popplers5.bandcamp.com/statdownload/album?sig=a%2Fb%2Bc%3D&opaque=%2f&.rand=")]
        [InlineData("https://bandcamp.com/statdownload/album?id=1", "https://bandcamp.com/statdownload/album?id=1&.rand=")]
        [InlineData("https://bandcamp.com/download/track", "https://bandcamp.com/statdownload/track?.rand=")]
        [InlineData("https://bandcamp.com/download/album?next=/download/other", "https://bandcamp.com/statdownload/album?next=/download/other&.rand=")]
        public async Task ResolveStatdownloadUrlAsync_UsesResolverPathAndPreservesSignedQuery(string input, string expected)
        {
            string? requested = null;
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) =>
                {
                    requested = request.Url.FullUri;
                    return new HttpResponse(request, new HttpHeader(), "{\"url\":\"https://popplers5.bandcamp.com/archive\"}", HttpStatusCode.OK);
                });
            await CreateClient().ResolveStatdownloadUrlAsync("identity=sentinel", input, "flac");
            Assert.StartsWith(expected, requested);
            Assert.Matches(@"^\d+&\.vrs=1$", requested![expected.Length..]);
        }

        [Theory]
        [InlineData("http://bandcamp.com/download/album?sig=sentinel")]
        [InlineData("https://bandcamp.com.evil.test/download/album?sig=sentinel")]
        [InlineData("https://user@bandcamp.com/download/album?sig=sentinel")]
        [InlineData("https://bandcamp.com:444/download/album?sig=sentinel")]
        public async Task ResolveStatdownloadUrlAsync_RejectsUntrustedInitialFormatLinkBeforeRequest(string input)
        {
            var error = await Assert.ThrowsAsync<DownloadException>(() =>
                CreateClient().ResolveStatdownloadUrlAsync("identity=sentinel", input, "flac"));
            _innerHttpClientMock.Verify(c => c.ExecuteAsync(It.IsAny<HttpRequest>()), Times.Never);
            Assert.DoesNotContain("sentinel", error.Message);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_RedirectPreservesTrustedArchiveLocationInsteadOfFallingBack()
        {
            const string target = "https://popplers5.bandcamp.com/archive?signature=sentinel";
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) => new HttpResponse(request,
                    new HttpHeader { { "Location", target } }, "<html>redirect</html>", HttpStatusCode.Found));
            using var destination = new System.IO.MemoryStream();
            var result = await CreateClient().ResolveStatdownloadUrlAsync("identity=sentinel",
                "https://bandcamp.com/statdownload/album?id=123", "flac", destination);
            Assert.NotNull(result);
            Assert.Equal(target, result.DownloadUrl);
            Assert.False(result.ArchiveWrittenToDestination);
            Assert.Empty(destination.ToArray());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("http://popplers5.bandcamp.com/archive")]
        [InlineData("https://bandcamp.com.evil.test/archive")]
        [InlineData("https://127.0.0.1/archive")]
        [InlineData("https://user@popplers5.bandcamp.com/archive")]
        [InlineData("https://popplers5.bandcamp.com:444/archive")]
        public async Task ResolveStatdownloadUrlAsync_RejectsUnsafeRedirectWithoutReturningFallback(string? location)
        {
            var calls = 0;
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) =>
                {
                    calls++;
                    var headers = new HttpHeader();
                    if (location != null) headers.Add("Location", location);
                    return new HttpResponse(request, headers, "", HttpStatusCode.Found);
                });
            var error = await Assert.ThrowsAsync<DownloadException>(() => CreateClient().ResolveStatdownloadUrlAsync(
                "identity=sentinel", "https://bandcamp.com/statdownload/album?id=123", "flac"));
            Assert.Equal(1, calls);
            Assert.DoesNotContain("sentinel", error.Message);
            if (location != null) Assert.DoesNotContain(location, error.Message);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_JsonWithUrl_ReturnsResolvedUrl()
        {
            // Arrange — statdownload response with JSON containing URL
            var statResponse = @"{""url"":""https://pop.s3.amazonaws.com/bandcamp/download/12345/album.zip?AWSAccessKeyId=AKIA&Signature=abc""}";

            SetupGetAsync(CreateStringResponse(statResponse));
            var client = CreateClient();

            // Act
            var result = await client.ResolveStatdownloadUrlAsync(
                "identity=testcookie",
                "https://bandcamp.com/statdownload/album/12345?sig=abc",
                "FLAC");

            // Assert
            Assert.NotNull(result);
            Assert.NotNull(result!.DownloadUrl);
            Assert.Contains("s3.amazonaws.com", result.DownloadUrl);
            Assert.Contains("album.zip", result.DownloadUrl);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_JsonWithEscapedSlashes_UnescapesCorrectly()
        {
            // Arrange — statdownload response with escaped forward slashes
            var statResponse = @"{""url"":""https:\/\/example.com\/path\/to\/file.zip""}";

            SetupGetAsync(CreateStringResponse(statResponse));
            var client = CreateClient();

            // Act
            var result = await client.ResolveStatdownloadUrlAsync(
                "identity=testcookie",
                "https://bandcamp.com/statdownload/album/12345",
                "FLAC");

            // Assert
            Assert.NotNull(result);
            Assert.Equal("https://example.com/path/to/file.zip", result!.DownloadUrl);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_JsonWithEscapedAmpersands_UnescapesCorrectly()
        {
            // Arrange — statdownload response with URL-encoded ampersands
            var statResponse = @"{""url"":""https://example.com/path\u0026param=value""}";

            SetupGetAsync(CreateStringResponse(statResponse));
            var client = CreateClient();

            // Act
            var result = await client.ResolveStatdownloadUrlAsync(
                "identity=testcookie",
                "https://bandcamp.com/statdownload/album/12345",
                "FLAC");

            // Assert
            Assert.NotNull(result);
            Assert.Contains("&param=value", result!.DownloadUrl);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_DirectUrl_ReturnsUrl()
        {
            // Arrange — response is just a plain URL (some Bandcamp responses)
            var directUrl = "https://pop.s3.amazonaws.com/bandcamp/download/12345/album.zip?sig=xyz";

            SetupGetAsync(CreateStringResponse(directUrl));
            var client = CreateClient();

            // Act
            var result = await client.ResolveStatdownloadUrlAsync(
                "identity=testcookie",
                "https://bandcamp.com/statdownload/album/12345",
                "FLAC");

            // Assert
            Assert.NotNull(result);
            Assert.Equal(directUrl.Trim(), result!.DownloadUrl);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_InvalidResponse_ReturnsNull()
        {
            // Arrange — garbled response with no URL
            SetupGetAsync(CreateStringResponse("error: not found"));
            var client = CreateClient();

            // Act
            var result = await client.ResolveStatdownloadUrlAsync(
                "identity=testcookie",
                "https://bandcamp.com/statdownload/album/12345",
                "FLAC");

            // Assert
            Assert.Null(result);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_BinaryArchiveResponse_ReturnsStatdownloadUrl()
        {
            // Arrange — some Bandcamp statdownload endpoints return archive bytes directly
            var request = new HttpRequest("https://bandcamp.com/statdownload/album/12345");
            var headers = new HttpHeader { { "Content-Type", "application/zip" } };
            var response = new HttpResponse(request, headers, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00 }, HttpStatusCode.OK);

            SetupExecuteAsync(response);
            var client = CreateClient();

            using var destination = new System.IO.MemoryStream();

            // Act
            var result = await client.ResolveStatdownloadUrlAsync(
                "identity=testcookie",
                "https://bandcamp.com/statdownload/album/12345?sig=abc",
                "flac",
                destination);

            // Assert
            Assert.NotNull(result);
            Assert.Null(result!.DownloadUrl);
            Assert.True(result.ArchiveWrittenToDestination);
            Assert.Equal(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00 }, destination.ToArray());
        }

        #endregion

        [Theory]
        [InlineData("callback({\"url\":\"not-a-uri\",\"retry_url\":\"\"});")]
        [InlineData("{\"url\":\"not-a-uri\"}")]
        [InlineData("{\"url\":\"http://bandcamp.com/file.zip\"}")]
        [InlineData("{\"url\":\"https://user:secret@bandcamp.com/file.zip\"}")]
        [InlineData("{\"url\":\"https://bandcamp.com/landing\",\"retry_url\":\"\"}")]
        [InlineData("{\"retry_url\":null}")]
        [InlineData("{\"url\":\"https://bandcamp.com:8443/archive.zip\"}")]
        [InlineData("{\"url\":\"https://bandcamp.com/archive.zip#fragment\"}")]
        public async Task ResolveStatdownloadUrlAsync_UnusablePointerFailsBeforeTransfer(string body)
        {
            SetupGetAsync(CreateStringResponse(body));
            var error = await Assert.ThrowsAsync<DownloadException>(() => CreateClient().ResolveStatdownloadUrlAsync(
                "identity=sentinel", "https://bandcamp.com/download/album/12345?sig=abc", "flac"));
            Assert.Contains("no usable archive pointer", error.Message);
            Assert.DoesNotContain("not-a-uri", error.Message);
            Assert.DoesNotContain("secret", error.Message);
        }

        [Theory]
        [InlineData("callback({\"url\":\"not-a-uri\",\"retry_url\":\"//bandcamp.com/archive.zip?sig=a%2Bb\"});")]
        [InlineData("{\"retry_url\":\"https://bandcamp.com/archive.zip?sig=a%2Bb\"}")]
        public async Task ResolveStatdownloadUrlAsync_UsesStructuredRetryPointer(string body)
        {
            SetupGetAsync(CreateStringResponse(body));
            var result = await CreateClient().ResolveStatdownloadUrlAsync(
                "identity=sentinel", "https://bandcamp.com/download/album/12345", "flac");
            Assert.Equal("https://bandcamp.com/archive.zip?sig=a%2Bb", result?.DownloadUrl);
        }

        [Theory]
        [InlineData("if ( window.Downloads ) { Downloads.statResult( {\"result\":\"ok\",\"url\":\"/status-only\",\"retry_url\":\"\",\"download_url\":\"https://bandcamp.com/archive.zip\"} ) };")]
        [InlineData("{\"result\":\"ok\",\"url\":\"/status-only\",\"download_url\":\"https://bandcamp.com/archive.zip\"}")]
        public async Task ResolveStatdownloadUrlAsync_CurrentBrowserSuccessUsesDownloadUrl(string body)
        {
            SetupGetAsync(CreateStringResponse(body));
            var result = await CreateClient().ResolveStatdownloadUrlAsync("identity=sentinel", "https://bandcamp.com/download/album/1?enc=flac", "flac");
            Assert.Equal("https://bandcamp.com/archive.zip", result?.DownloadUrl);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_CurrentBrowserSuccessWithoutPointerUsesOriginalFormatLink()
        {
            SetupGetAsync(CreateStringResponse("if ( window.Downloads ) { Downloads.statResult( {\"result\":\"ok\",\"url\":\"/status-only\"} ) };"));
            var result = await CreateClient().ResolveStatdownloadUrlAsync("identity=sentinel", "https://bandcamp.com/download/album/1?enc=flac", "flac");
            Assert.Equal("https://bandcamp.com/download/album/1?enc=flac", result?.DownloadUrl);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_CurrentBrowserExpirationDoesNotFetchStatusUrlOrRetryCredentials()
        {
            SetupGetAsync(CreateStringResponse("if ( window.Downloads ) { Downloads.statResult( {\"result\":\"err\",\"errortype\":\"ExpirationError\",\"url\":\"/status-only\",\"retry_url\":\"\"} ) };"));
            var error = await Assert.ThrowsAsync<BandcampLinkExpiredException>(() => CreateClient().ResolveStatdownloadUrlAsync(
                "identity=sentinel", "https://bandcamp.com/download/album/1?enc=flac", "flac"));
            Assert.Contains("download link has expired", error.Message);
            Assert.DoesNotContain("identity", error.Message);
            _innerHttpClientMock.Verify(c => c.ExecuteAsync(It.IsAny<HttpRequest>()), Times.Once);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_FreeDownloadReissuedAsRetryUrl_UsesRetryUrl()
        {
            // Shape observed live for an anonymous artist-enabled free download (2026-12-10).
            SetupGetAsync(CreateStringResponse("if ( window.Downloads ) { Downloads.statResult( {\"result\":\"err\",\"retry_url\":\"https://popplers5.bandcamp.com/download/track?enc=mp3-v0&fsig=new&id=1&ts=2.5\",\"errortype\":\"ExpiredFreeDownloadError\",\"url\":\"popplers5.bandcamp.com/statdownload/track?enc=mp3-v0\",\"host\":\"x\"} ) };"));

            var result = await CreateClient().ResolveStatdownloadUrlAsync(
                string.Empty, "https://popplers5.bandcamp.com/download/track?enc=mp3-v0&fsig=old&id=1&ts=1.5", "mp3-v0");

            Assert.Equal("https://popplers5.bandcamp.com/download/track?enc=mp3-v0&fsig=new&id=1&ts=2.5", result?.DownloadUrl);
        }

        [Theory]
        [InlineData("\"\"", "download link has expired", true)]
        [InlineData("\"https://files.example.com/free.mp3\"", "outside Bandcamp", false)]
        public async Task ResolveStatdownloadUrlAsync_FreeDownloadWithoutUsableRetry_Throws(string retryUrl, string expected, bool expired)
        {
            SetupGetAsync(CreateStringResponse("{\"result\":\"err\",\"errortype\":\"ExpiredFreeDownloadError\",\"retry_url\":" + retryUrl + "}"));

            var error = await Assert.ThrowsAnyAsync<DownloadException>(() => CreateClient().ResolveStatdownloadUrlAsync(
                string.Empty, "https://popplers5.bandcamp.com/download/track?enc=flac&fsig=old&id=1&ts=1.5", "flac"));

            Assert.Contains(expected, error.Message);
            Assert.Equal(expired, error is BandcampLinkExpiredException);
            _innerHttpClientMock.Verify(c => c.ExecuteAsync(It.IsAny<HttpRequest>()), Times.Once);
        }

        [Fact]
        public async Task ResolveStatdownloadUrlAsync_PurchaseExpirationWithRetryUrl_StillThrows()
        {
            // Only the free-download error re-issues a link; purchase expiry semantics are unchanged.
            SetupGetAsync(CreateStringResponse("{\"result\":\"err\",\"errortype\":\"ExpirationError\",\"retry_url\":\"https://popplers5.bandcamp.com/download/album?enc=flac&sig=x\"}"));

            var error = await Assert.ThrowsAsync<BandcampLinkExpiredException>(() => CreateClient().ResolveStatdownloadUrlAsync(
                "identity=sentinel", "https://popplers5.bandcamp.com/download/album?enc=flac&sig=old", "flac"));

            Assert.Contains("download link has expired", error.Message);
        }

        [Theory]
        [InlineData("https://popplers5.bandcamp.com/statdownload/album/1?enc=flac", true)]
        [InlineData("https://popplers12.bandcamp.com/statdownload/track/1", true)]
        [InlineData("https://artist.bandcamp.com/statdownload/album/1", false)]
        [InlineData("https://popplers5.bandcamp.com.evil.test/statdownload/album/1", false)]
        [InlineData("https://popplers5.bandcamp.com/album/1", false)]
        public async Task ResolveStatdownloadUrlAsync_SendsOnlyMinimalIdentityToDownloadServers(string url, bool expected)
        {
            HttpRequest? sent = null;
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest r) =>
            {
                sent = r;
                return new HttpResponse(r, new HttpHeader(), "{\"result\":\"ok\",\"download_url\":\"https://bcbits.com/archive.zip\"}", HttpStatusCode.OK);
            });
            if(url.Contains("evil.test"))
            {
                await Assert.ThrowsAsync<DownloadException>(() => CreateClient().ResolveStatdownloadUrlAsync("identity=sentinel; unrelated=private", url, "flac"));
                Assert.Null(sent);
                return;
            }
            await CreateClient().ResolveStatdownloadUrlAsync("identity=sentinel; unrelated=private", url, "flac");
            Assert.Equal(expected ? "identity=sentinel" : null, sent!.Headers.GetValues("Cookie")?.SingleOrDefault());
        }

        [Theory]
        [InlineData("https://popplers5.bandcamp.com/download/album/1", true)]
        [InlineData("https://popplers12.bandcamp.com/download/track/1", true)]
        [InlineData("https://artist.bandcamp.com/download/album/1", false)]
        [InlineData("https://popplers5.bandcamp.com.evil.test/download/album/1", false)]
        [InlineData("https://popplers5.bandcamp.com/archive.zip", false)]
        [InlineData("https://bcbits.com/download/album/1", false)]
        public async Task DownloadFileAsync_MinimalIdentityIsConfinedToExactDownloadServerPaths(string url, bool expected)
        {
            HttpRequest? sent = null;
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest r) =>
            {
                sent = r;
                return new HttpResponse(r, new HttpHeader { { "Content-Type", "application/zip" } }, new byte[] { 1,2 }, HttpStatusCode.OK);
            });
            using var destination = new System.IO.MemoryStream();
            await CreateClient().DownloadFileAsync("identity=sentinel; unrelated=private", url, destination);
            Assert.Equal(expected ? "identity=sentinel" : null, sent!.Headers.GetValues("Cookie")?.SingleOrDefault());
        }

        [Theory]
        [InlineData("https://popplers5.bandcamp.com:444/download/album/1?sig=private-sentinel")]
        [InlineData("http://popplers5.bandcamp.com/download/album/1?sig=private-sentinel")]
        [InlineData("https://user@popplers5.bandcamp.com/download/album/1?sig=private-sentinel")]
        [InlineData("https://popplers5.bandcamp.com/download/album/1#fragment?sig=private-sentinel")]
        public async Task DownloadFileAsync_UnsafeInitialUrlRefusedBeforeRequestWithoutLeakingUrl(string url)
        {
            using var destination = new System.IO.MemoryStream();
            var error = await Assert.ThrowsAsync<DownloadException>(() => CreateClient().DownloadFileAsync("identity=sentinel", url, destination));
            Assert.DoesNotContain("private-sentinel", error.Message);
            _innerHttpClientMock.Verify(c => c.ExecuteAsync(It.IsAny<HttpRequest>()), Times.Never);
        }

        [Fact]
        public async Task DownloadFileAsync_DropsMinimalIdentityPermanentlyAcrossDownloadServerRedirects()
        {
            var headers = new System.Collections.Generic.List<string?>();
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest r) =>
            {
                headers.Add(r.Headers.GetValues("Cookie")?.SingleOrDefault());
                return headers.Count < 3
                    ? new HttpResponse(r, new HttpHeader { { "Location", headers.Count == 1 ? "https://popplers6.bandcamp.com/download/album/2" : "https://popplers5.bandcamp.com/download/album/3" } }, "", HttpStatusCode.Found)
                    : new HttpResponse(r, new HttpHeader { { "Content-Type", "application/zip" } }, new byte[] { 1,2 }, HttpStatusCode.OK);
            });
            using var destination = new System.IO.MemoryStream();
            await CreateClient().DownloadFileAsync("identity=sentinel; unrelated=private", "https://popplers5.bandcamp.com/download/album/1", destination);
            Assert.Equal(new string?[] { "identity=sentinel", null, null }, headers);
        }

        #region DownloadFileAsync Tests

        [Fact]
        public async Task DownloadFileAsync_FollowsTrustedArchiveRedirectWithoutForwardingIdentity()
        {
            var requests = new System.Collections.Generic.List<HttpRequest>();
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) =>
                {
                    requests.Add(request);
                    if (requests.Count == 1)
                        return new HttpResponse(request,
                            new HttpHeader { { "Location", "https://popplers5.bandcamp.com/archive.zip?signature=sentinel" } },
                            "redirect body", HttpStatusCode.Found);
                    return new HttpResponse(request, new HttpHeader { { "Content-Type", "application/zip" } },
                        new byte[] { 0x50, 0x4b, 0x03, 0x04 }, HttpStatusCode.OK);
                });
            using var destination = new System.IO.MemoryStream();
            await CreateClient().DownloadFileAsync("identity=sentinel", "https://bandcamp.com/download/archive", destination);
            Assert.Equal(2, requests.Count);
            Assert.Single(requests[0].Headers.GetValues("Cookie"));
            Assert.True(requests[1].Headers.GetValues("Cookie") == null || requests[1].Headers.GetValues("Cookie").Length == 0);
            Assert.All(requests, r => Assert.False(r.AllowAutoRedirect));
            Assert.Equal(new byte[] { 0x50, 0x4b, 0x03, 0x04 }, destination.ToArray());
        }

        [Theory]
        [InlineData("http://popplers5.bandcamp.com/archive")]
        [InlineData("https://bandcamp.com.evil.test/archive")]
        [InlineData("https://127.0.0.1/archive")]
        [InlineData("https://user@popplers5.bandcamp.com/archive")]
        [InlineData("https://popplers5.bandcamp.com:444/archive")]
        [InlineData("https://popplers5.bandcamp.com/archive#fragment")]
        [InlineData("https://bandcamp.com/download/archive")]
        [InlineData("")]
        public async Task DownloadFileAsync_RefusesUnsafeOrCyclicRedirectBeforeSecondRequest(string location)
        {
            var calls = 0;
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) =>
                {
                    calls++;
                    return new HttpResponse(request, new HttpHeader { { "Location", location } }, "", HttpStatusCode.Found);
                });
            using var destination = new System.IO.MemoryStream();
            var error = await Assert.ThrowsAsync<DownloadException>(() =>
                CreateClient().DownloadFileAsync("identity=sentinel", "https://bandcamp.com/download/archive", destination));
            Assert.Equal(1, calls);
            Assert.DoesNotContain(location.Length == 0 ? "sentinel" : location, error.Message);
            Assert.Empty(destination.ToArray());
        }

        [Fact]
        public async Task DownloadFileAsync_StopsAfterThreeRedirects()
        {
            var calls = 0;
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) => new HttpResponse(request,
                    new HttpHeader { { "Location", "https://popplers5.bandcamp.com/archive/" + ++calls } }, "", HttpStatusCode.Found));
            using var destination = new System.IO.MemoryStream();
            await Assert.ThrowsAsync<DownloadException>(() =>
                CreateClient().DownloadFileAsync("identity=sentinel", "https://bandcamp.com/download/archive", destination));
            Assert.Equal(4, calls);
        }

        [Fact]
        public async Task DownloadFileAsync_DoesNotRestoreIdentityWhenRedirectChainReturnsToAccountHost()
        {
            var requests = new System.Collections.Generic.List<HttpRequest>();
            _innerHttpClientMock.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) =>
                {
                    requests.Add(request);
                    if (requests.Count < 3)
                        return new HttpResponse(request, new HttpHeader { { "Location", requests.Count == 1
                            ? "https://popplers5.bandcamp.com/archive" : "https://bandcamp.com/download/final" } }, "", HttpStatusCode.Found);
                    return new HttpResponse(request, new HttpHeader(), new byte[] { 1, 2 }, HttpStatusCode.OK);
                });
            using var destination = new System.IO.MemoryStream();
            await CreateClient().DownloadFileAsync("identity=sentinel", "https://bandcamp.com/download/archive", destination);
            Assert.Equal(3, requests.Count);
            Assert.All(requests.Skip(1), r => Assert.True(r.Headers.GetValues("Cookie") == null || r.Headers.GetValues("Cookie").Length == 0));
        }

        [Fact]
        public async Task DownloadFileAsync_HtmlResponse_ThrowsDownloadException()
        {
            // Arrange — Bandcamp returns HTML instead of ZIP (expired URL)
            var htmlResponse = "<html><body>Error: download expired</body></html>";
            var request = new HttpRequest("https://example.com/file.zip");

            // Create response with text/html content type
            var headers = new HttpHeader { { "Content-Type", "text/html; charset=utf-8" } };
            var response = new HttpResponse(request, headers, htmlResponse, HttpStatusCode.OK);

            _innerHttpClientMock
                .Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync(response);

            var client = CreateClient();

            // Act & Assert
            var ex = await Assert.ThrowsAsync<DownloadException>(
                () => client.DownloadFileAsync("identity=testcookie", "https://example.com/file.zip", new System.IO.MemoryStream()));

            Assert.Contains("HTML response", ex.Message);
        }

        #endregion

        #region GetCollectionAsync Tests

        [Fact]
        public async Task GetCollectionAsync_UsesInitialOlderThanTokenWhenNotProvided()
        {
            // Arrange
            HttpRequest? capturedRequest = null;
            SetupExecuteAsync(CreateStringResponse(@"{""items"": []}"));

            _innerHttpClientMock
                .Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .Callback<HttpRequest>(req => capturedRequest = req)
                .ReturnsAsync(CreateStringResponse(@"{""items"": []}"));

            var client = CreateClient();

            // Act
            await client.GetCollectionAsync("identity=testcookie", 12345678);

            // Assert
            Assert.NotNull(capturedRequest);
            var body = System.Text.Encoding.UTF8.GetString(capturedRequest!.ContentData);
            Assert.Contains("\"older_than_token\":\"", body);
            Assert.DoesNotContain("\"older_than_token\":\"\"", body);
            Assert.Contains(":0:a::", body);
        }

        [Fact]
        public async Task GetCollectionAsync_ValidResponse_ReturnsItems()
        {
            // Arrange
            var collectionJson = @"{
                ""items"": [
                    {
                        ""item_id"": 100,
                        ""item_type"": ""album"",
                        ""band_id"": 200,
                        ""token"": ""abc123"",
                        ""item_url"": ""https://test.bandcamp.com/album/test-album"",
                        ""item_title"": ""Test Album"",
                        ""band_name"": ""Test Artist""
                    },
                    {
                        ""item_id"": 101,
                        ""item_type"": ""track"",
                        ""band_id"": 201,
                        ""token"": ""def456"",
                        ""url"": ""https://other.bandcamp.com/track/test-track"",
                        ""title"": ""Test Track"",
                        ""artist"": ""Other Artist""
                    }
                ]
            }";

            SetupExecuteAsync(CreateStringResponse(collectionJson));
            var client = CreateClient();

            // Act
            var items = await client.GetCollectionAsync("identity=testcookie", 12345678);

            // Assert
            Assert.Equal(2, items.Count);

            Assert.Equal(100, items[0].ItemId);
            Assert.Equal("album", items[0].ItemType);
            Assert.Equal(200, items[0].BandId);
            Assert.Equal("abc123", items[0].Token);
            Assert.Equal("https://test.bandcamp.com/album/test-album", items[0].ItemUrl);
            Assert.Equal("Test Album", items[0].Title);
            Assert.Equal("Test Artist", items[0].BandName);

            Assert.Equal(101, items[1].ItemId);
            Assert.Equal("track", items[1].ItemType);
            Assert.Equal("https://other.bandcamp.com/track/test-track", items[1].ItemUrl);
            Assert.Equal("Test Track", items[1].Title);
            Assert.Equal("Other Artist", items[1].BandName);
        }

        [Fact]
        public async Task GetCollectionAsync_RedownloadUrls_Metadata_AndDownloadableState_AreParsed()
        {
            // Arrange
            var collectionJson = @"{
                ""redownload_urls"": {
                    ""a555"": ""https://bandcamp.com/download?type=album&id=555""
                },
                ""items"": [
                    {
                        ""item_id"": 555,
                        ""item_type"": ""album"",
                        ""band_id"": 200,
                        ""sale_item_type"": ""a"",
                        ""sale_item_id"": 555,
                        ""token"": ""abc123"",
                        ""item_url"": ""https://fresh.bandcamp.com/album/fresh"",
                        ""item_title"": ""Fresh"",
                        ""band_name"": ""Fresh"",
                        ""num_tracks"": 8,
                        ""release_date"": ""2024-01-02T00:00:00Z""
                    },
                    {
                        ""item_id"": 777,
                        ""item_type"": ""album"",
                        ""band_id"": 201,
                        ""sale_item_type"": ""a"",
                        ""sale_item_id"": 777,
                        ""token"": ""def456"",
                        ""item_url"": ""https://fresh.bandcamp.com/album/no-download"",
                        ""item_title"": ""No Download"",
                        ""band_name"": ""Fresh""
                    }
                ]
            }";

            SetupExecuteAsync(CreateStringResponse(collectionJson));
            var client = CreateClient();

            // Act
            var items = await client.GetCollectionAsync("identity=testcookie", 12345678);

            // Assert
            Assert.Equal(2, items.Count);

            var downloadable = items[0];
            Assert.Equal("a", downloadable.SaleItemType);
            Assert.Equal(555, downloadable.SaleItemId);
            Assert.Equal("https://bandcamp.com/download?type=album&id=555", downloadable.DownloadPageUrl);
            Assert.Equal(8, downloadable.TrackCount);
            Assert.Equal("2024-01-02T00:00:00Z", downloadable.ReleaseDate);
            Assert.True(downloadable.IsDownloadable);

            var nonDownloadable = items[1];
            Assert.False(nonDownloadable.IsDownloadable);
            Assert.Null(nonDownloadable.DownloadPageUrl);
        }

        [Fact]
        public async Task GetCollectionAsync_EmptyItems_ReturnsEmptyList()
        {
            // Arrange
            var collectionJson = @"{""items"": []}";

            SetupExecuteAsync(CreateStringResponse(collectionJson));
            var client = CreateClient();

            // Act
            var items = await client.GetCollectionAsync("identity=testcookie", 12345678);

            // Assert
            Assert.Empty(items);
        }

        [Fact]
        public async Task GetDownloadableCollectionAsync_SkipsNonDownloadable_AndDeduplicatesByDownloadPage()
        {
            // Arrange
            var firstPage = @"{
                ""redownload_urls"": {
                    ""a100"": ""https://bandcamp.com/download?type=album&id=100"",
                    ""a101"": ""https://bandcamp.com/download?type=album&id=100""
                },
                ""items"": [
                    {
                        ""item_id"": 100,
                        ""item_type"": ""album"",
                        ""sale_item_type"": ""a"",
                        ""sale_item_id"": 100,
                        ""token"": ""tok-100"",
                        ""item_title"": ""Fresh"",
                        ""band_name"": ""Fresh""
                    },
                    {
                        ""item_id"": 101,
                        ""item_type"": ""album"",
                        ""sale_item_type"": ""a"",
                        ""sale_item_id"": 101,
                        ""token"": ""tok-101"",
                        ""item_title"": ""Fresh Duplicate"",
                        ""band_name"": ""Fresh""
                    },
                    {
                        ""item_id"": 102,
                        ""item_type"": ""album"",
                        ""sale_item_type"": ""a"",
                        ""sale_item_id"": 102,
                        ""token"": ""tok-102"",
                        ""item_title"": ""No Download"",
                        ""band_name"": ""Fresh""
                    }
                ]
            }";

            var secondPage = @"{""items"": []}";

            _innerHttpClientMock
                .SetupSequence(c => c.ExecuteAsync(It.Is<HttpRequest>(r => r.Method == System.Net.Http.HttpMethod.Post)))
                .ReturnsAsync(CreateStringResponse(firstPage))
                .ReturnsAsync(CreateStringResponse(secondPage));

            var client = CreateClient();

            // Act
            var items = await client.GetDownloadableCollectionAsync("identity=testcookie", 12345678, maxPages: 5);

            // Assert
            Assert.Single(items);
            Assert.Equal(100, items[0].ItemId);
            Assert.Equal("https://bandcamp.com/download?type=album&id=100", items[0].DownloadPageUrl);
        }

        [Fact]
        public async Task GetCollectionAsync_InvalidJson_ReturnsEmptyList()
        {
            // Arrange — garbled response should not throw
            SetupExecuteAsync(CreateStringResponse("not valid json"));
            var client = CreateClient();

            // Act
            var items = await client.GetCollectionAsync("identity=testcookie", 12345678);

            // Assert — gracefully returns empty list
            Assert.Empty(items);
        }

        [Fact]
        public async Task GetCollectionAsync_TralbumsKey_ReturnsItems()
        {
            // Arrange — response uses "tralbums" instead of "items"
            var collectionJson = @"{
                ""tralbums"": [
                    {
                        ""item_id"": 300,
                        ""item_type"": ""album"",
                        ""band_id"": 400,
                        ""token"": ""xyz789"",
                        ""item_url"": ""https://tralbum.bandcamp.com/album/test"",
                        ""item_title"": ""Tralbum Test""
                    }
                ]
            }";

            SetupExecuteAsync(CreateStringResponse(collectionJson));
            var client = CreateClient();

            // Act
            var items = await client.GetCollectionAsync("identity=testcookie", 12345678);

            // Assert
            Assert.Single(items);
            Assert.Equal(300, items[0].ItemId);
            Assert.Equal("Tralbum Test", items[0].Title);
        }

        #endregion

        #region Credential Leakage Tests

        [Fact]
        public void NoCookieValuesInSourceFiles()
        {
            // Grep all download client source files for patterns that could log cookie values.
            // We look for logger calls that pass variables containing cookie data directly.
            // Safe patterns (allowed):
            //   - "cookies are required", "cookies may be", "cookies from browser"
            //   - "cookies not configured", "session cookies"
            //   - "Cookie" header injection in BandcampHttpClient (Set("Cookie", cookies))
            //   - PrivacyLevel.Password on field definition
            //   - IsNullOrWhiteSpace checks
            // Unsafe patterns (flagged):
            //   - _logger.Xxx("{0}", cookies) where cookies holds the actual value
            //   - Logging Settings.Cookies as an argument

            var srcDir = System.IO.Path.GetFullPath(
                System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(typeof(BandcampApiClientFixture).Assembly.Location)!,
                    "..", "..", "..", "..", "..",
                    "src", "Lidarr.Plugin.Bandcamp"));

            if (!System.IO.Directory.Exists(srcDir))
            {
                // Skip if not running from standard project layout
                return;
            }

            var sourceFiles = System.IO.Directory.GetFiles(srcDir, "*.cs", System.IO.SearchOption.AllDirectories);
            var violations = new System.Collections.Generic.List<string>();

            foreach (var file in sourceFiles)
            {
                var lines = System.IO.File.ReadAllLines(file);
                var fileName = System.IO.Path.GetFileName(file);

                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();

                    // Skip comments
                    if (line.StartsWith("//") || line.StartsWith("///") || line.StartsWith("*"))
                    {
                        continue;
                    }

                    // Skip non-logging lines
                    if (!line.Contains("_logger.") && !line.Contains("Logger."))
                    {
                        continue;
                    }

                    // Check for logger calls that pass a variable named 'cookies' as a format argument
                    // This pattern catches: _logger.Xxx("...", cookies) or _logger.Xxx("...", item.Cookies)
                    // but not: _logger.Xxx("cookies are required") (string literal, not variable)
                    var lowerLine = line.ToLowerInvariant();

                    // Flag if a logger call uses a cookies variable as an argument (not in a string literal)
                    // We check for the pattern: logger method call where 'cookies' or 'Cookies' appears
                    // outside of a string literal
                    if ((lowerLine.Contains("cookies") || lowerLine.Contains("cookie")) &&
                        !lowerLine.Contains("cookies are") &&
                        !lowerLine.Contains("cookies may") &&
                        !lowerLine.Contains("cookies from") &&
                        !lowerLine.Contains("cookies not") &&
                        !lowerLine.Contains("session cookies") &&
                        !lowerLine.Contains("cookie auth") &&
                        !lowerLine.Contains("cookie test") &&
                        !lowerLine.Contains("test cookie") &&
                        !lowerLine.Contains("validat") &&
                        !lowerLine.Contains("fielddefinition") &&
                        !lowerLine.Contains("privacy") &&
                        !lowerLine.Contains("fieldtype") &&
                        !lowerLine.Contains("helptext") &&
                        !line.Contains("Set(\"Cookie\"", StringComparison.OrdinalIgnoreCase) &&
                        !lowerLine.Contains("are not set") &&
                        !lowerLine.Contains("is not set"))
                    {
                        // Additional check: is 'cookies' used as a method argument vs in a string?
                        // If the line has _logger.Xxx(... cookies ...) where cookies is a variable reference
                        // (not inside quotes), that's a violation.
                        // Simpler: if we see "cookies)" or "Cookies)" or "cookies," it's being passed as an arg
                        if (line.Contains("cookies)", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Cookies)", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("cookies,", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Cookies,", StringComparison.OrdinalIgnoreCase))
                        {
                            violations.Add($"{fileName}:{i + 1}: {line}");
                        }
                    }
                }
            }

            Assert.Empty(violations);
        }

        [Fact]
        public void NoCredentialValuesLoggedInSourceFiles()
        {
            var srcDir = System.IO.Path.GetFullPath(
                System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(typeof(BandcampApiClientFixture).Assembly.Location)!,
                    "..", "..", "..", "..", "..",
                    "src", "Lidarr.Plugin.Bandcamp"));

            Assert.True(System.IO.Directory.Exists(srcDir), $"Source directory not found: {srcDir}");

            var argPattern = new System.Text.RegularExpressions.Regex(
                @"[,(]\s*[\w.]*(email|password|verificationcode|code)\s*[,)]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var violations = new System.Collections.Generic.List<string>();

            foreach (var file in System.IO.Directory.GetFiles(srcDir, "*.cs", System.IO.SearchOption.AllDirectories))
            {
                var lines = System.IO.File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    if (line.StartsWith("//") || (!line.Contains("_logger.") && !line.Contains("Logger.")))
                    {
                        continue;
                    }

                    // Strip string literals so only arguments are checked.
                    var code = System.Text.RegularExpressions.Regex.Replace(line, "\"(?:[^\"\\\\]|\\\\.)*\"", "\"\"");
                    if (argPattern.IsMatch(code))
                    {
                        violations.Add($"{System.IO.Path.GetFileName(file)}:{i + 1}: {line}");
                    }
                }
            }

            Assert.Empty(violations);
        }

        /// <summary>
        /// A URL or link handed to a logger, on any line of the statement, goes through
        /// <c>BandcampDownloadLink.Redact</c>. Signed download links carry <c>sig</c>, <c>payment_id</c> and <c>id</c>.
        /// </summary>
        [Fact]
        public void NoRawUrlsLoggedInSourceFiles()
        {
            var srcDir = System.IO.Path.GetFullPath(
                System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(typeof(BandcampApiClientFixture).Assembly.Location)!,
                    "..", "..", "..", "..", "..",
                    "src", "Lidarr.Plugin.Bandcamp"));

            // Public search page; the query is the artist and album being searched for, nothing signed.
            var allowed = new System.Collections.Generic.HashSet<string> { "searchUrl" };
            var statement = new System.Text.RegularExpressions.Regex(@"_logger\.(Trace|Debug|Info|Warn|Error|Fatal)\((?<args>[^;]*);",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            var urlArgument = new System.Text.RegularExpressions.Regex(@"(?<![\w.])(?<name>[\w.]*(Url|Uri|Link|Href))\b(?!\s*\()",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var violations = new System.Collections.Generic.List<string>();

            foreach (var file in System.IO.Directory.GetFiles(srcDir, "*.cs", System.IO.SearchOption.AllDirectories))
            {
                // String literals go first (they may hold ';'); an interpolated string keeps its holes.
                var code = System.Text.RegularExpressions.Regex.Replace(System.IO.File.ReadAllText(file), "\\$?\"(?:[^\"\\\\]|\\\\.)*\"",
                    m => m.Value.StartsWith("$", StringComparison.Ordinal)
                        ? string.Join(" ", System.Text.RegularExpressions.Regex.Matches(m.Value, @"\{[^{}]*\}").Select(h => h.Value))
                        : "\"\"");
                foreach (System.Text.RegularExpressions.Match match in statement.Matches(code))
                {
                    var args = System.Text.RegularExpressions.Regex.Replace(match.Groups["args"].Value, @"BandcampDownloadLink\.Redact\([^()]*(\([^()]*\))?[^()]*\)", "REDACTED");
                    foreach (System.Text.RegularExpressions.Match arg in urlArgument.Matches(args))
                    {
                        var name = arg.Groups["name"].Value;
                        if (!allowed.Contains(name.Split('.')[^1]))
                        {
                            violations.Add($"{System.IO.Path.GetFileName(file)}: {name} in {match.Value.Trim()}");
                        }
                    }
                }
            }

            Assert.Empty(violations);
        }

        [Theory]
        [InlineData("Email")]
        [InlineData("Password")]
        [InlineData("VerificationCode")]
        public void CredentialFieldsUsePrivacyLevelPassword(string property)
        {
            var prop = typeof(BandcampDownloadSettings).GetProperty(property);
            Assert.NotNull(prop);

            var attr = prop!.GetCustomAttributes(false)
                .OfType<NzbDrone.Core.Annotations.FieldDefinitionAttribute>()
                .FirstOrDefault();

            Assert.NotNull(attr);
            Assert.Equal(PrivacyLevel.Password, attr!.Privacy);
        }

        [Fact]
        public void CookieFieldUsesPrivacyLevelPassword()
        {
            // Verify that the Cookies field in BandcampDownloadSettings is marked with PrivacyLevel.Password
            var settingsType = typeof(BandcampDownloadSettings);
            var cookiesProp = settingsType.GetProperty("Cookies");
            Assert.NotNull(cookiesProp);

            var attr = cookiesProp!.GetCustomAttributes(false)
                .OfType<NzbDrone.Core.Annotations.FieldDefinitionAttribute>()
                .FirstOrDefault();

            Assert.NotNull(attr);
            Assert.Equal(PrivacyLevel.Password, attr!.Privacy);
        }

        #endregion
    }
}
