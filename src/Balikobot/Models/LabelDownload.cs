namespace Balikobot;

/// <summary>A provider label streamed by <see cref="BalikobotClient.DownloadLabelToAsync"/> or <see cref="BalikobotClient.DownloadBatchLabelsToAsync"/>.</summary>
/// <param name="Filename">The file name for the body. It comes from the <c>Content-Disposition</c> header, from the last path segment of the label URL or from the media type, and it never contains a path separator or a control character.</param>
/// <param name="MediaType">The label media type: "application/pdf" or "application/zpl" for a single label, "application/zip" for a batch archive.</param>
public sealed record LabelDownload(string Filename, string MediaType);
