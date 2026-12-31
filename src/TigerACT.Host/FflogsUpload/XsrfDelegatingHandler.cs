using System.Net;
using System.Net.Http;


namespace TigerACT.Host.FflogsUpload
{
    public sealed class XsrfDelegatingHandler : DelegatingHandler
    {
        private readonly CookieContainer _cookies;
        private readonly Uri _baseUri;

        public XsrfDelegatingHandler(CookieContainer cookies, Uri baseUri, HttpMessageHandler innerHandler)
            : base(innerHandler)
        {
            _cookies = cookies;
            _baseUri = baseUri;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove("X-XSRF-TOKEN");
            if (request.RequestUri is not { IsAbsoluteUri: true } uri || uri.Scheme != _baseUri.Scheme ||
                uri.Port != _baseUri.Port || !string.Equals(uri.IdnHost, _baseUri.IdnHost, StringComparison.OrdinalIgnoreCase))
                return base.SendAsync(request, cancellationToken);
            var xsrfCookie = _cookies.GetCookies(_baseUri)["XSRF-TOKEN"]?.Value;
            if (!string.IsNullOrEmpty(xsrfCookie))
            {
                request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", Uri.UnescapeDataString(xsrfCookie));
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}

