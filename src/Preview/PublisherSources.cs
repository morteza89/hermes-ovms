using System.Net;
using HermesOvms.Installer;

internal sealed class PublisherSources(IEnumerable<ApprovedTarget> targets,HttpMessageHandler? transport=null) : DelegatingHandler(transport??new SocketsHttpHandler
    { AllowAutoRedirect=false, UseCookies=false, UseProxy=false, Credentials=null })
{
    private readonly HashSet<Uri> sources=targets.Select(target=>target.Artifact.Url).ToHashSet();
    internal static bool Allowed(Uri origin, Uri next) => next.IsAbsoluteUri && next.Scheme=="https" && next.IsDefaultPort &&
        next.UserInfo.Length==0 && next.Fragment.Length==0 && (next.Host==origin.Host || origin.Host switch
        {
            "github.com" => next.Host=="release-assets.githubusercontent.com",
            "huggingface.co" => next.Host is "us.aws.cdn.hf.co" or "cas-bridge.xethub.hf.co",
            _ => false
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
    {
        if(request.Method!=HttpMethod.Get || request.RequestUri is not {} origin || !sources.Contains(origin) || origin.Host is not ("github.com" or "huggingface.co"))
            throw new InvalidDataException("Not a signed publisher source.");
        var next=origin;
        for(var hop=0;hop<=6;hop++)
        {
            using var get=new HttpRequestMessage(HttpMethod.Get,next);
            HttpResponseMessage response;
            try { response=await base.SendAsync(get,token); }
            catch(HttpRequestException error) when(error.HttpRequestError==HttpRequestError.SecureConnectionError)
            {
                throw new HttpRequestException(error.HttpRequestError,$"Secure connection to {next.IdnHost} failed. Use an approved network or the prepared offline-inputs folder beside Setup; do not delete the install cache.",error);
            }
            if(response.StatusCode is HttpStatusCode.OK)return response;
            if(response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
            {
                if(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {response.Dispose();throw new InvalidDataException($"Publisher denied or removed signed source {origin.AbsolutePath}. Check access/license; no mirror or redistribution fallback.");}
                return response;
            }
            using(response)
            {
                if(response.Headers.Location is not {} location || !Uri.TryCreate(next,location,out var resolved) || !Allowed(origin,resolved))
                    throw new InvalidDataException("Unapproved publisher redirect. No bytes accepted.");
                next=resolved;
            }
        }
        throw new InvalidDataException("Publisher redirect limit exceeded.");
    }
}