using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Writes a value as a JSON attachment straight to the response, without first copying it into one array.</summary>
/// <typeparam name="T">The serialized value type.</typeparam>
internal sealed class JsonDownloadResult<T> : IActionResult
{
    private readonly T _value;
    private readonly string _fileName;

    /// <summary>Initializes a new instance of the <see cref="JsonDownloadResult{T}"/> class.</summary>
    /// <param name="value">The value to serialize.</param>
    /// <param name="fileName">The suggested download file name.</param>
    public JsonDownloadResult(T value, string fileName)
    {
        _value = value;
        _fileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
    }

    /// <inheritdoc />
    public async Task ExecuteResultAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.HttpContext.Response;
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(_fileName);
        response.ContentType = "application/json";
        response.Headers.ContentDisposition = disposition.ToString();
        await JsonSerializer.SerializeAsync(response.Body, _value, cancellationToken: context.HttpContext.RequestAborted).ConfigureAwait(false);
    }
}
