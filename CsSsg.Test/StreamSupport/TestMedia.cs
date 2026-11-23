namespace CsSsg.Test.StreamSupport;

/// <summary>
/// Test payload pairing a media content type with its data stream.
/// </summary>
/// <param name="ContentType">MIME content type</param>
/// <param name="ContentStream">media data stream</param>
public record TestMedia(string ContentType, Stream ContentStream);
