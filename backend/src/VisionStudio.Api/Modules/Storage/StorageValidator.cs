using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;

namespace VisionStudio.Api.Modules.Storage;

public sealed class StorageValidator
{
    public void ValidateMediaImportRequest(HttpRequest request, MediaLibraryService media)
    {
        if (!request.HasFormContentType)
            throw new ApiValidationException("Media import requires multipart/form-data.");
        if (request.ContentLength is > 0)
            media.EnsureIncomingRequestCapacity(request.ContentLength.Value);
    }

    public (string Collection, string Label) ValidateMediaImportForm(IFormCollection form, MediaLibraryService media)
    {
        var collection = form["collection"].ToString();
        var label = form["label"].ToString();
        if (string.IsNullOrWhiteSpace(collection))
            throw new ApiValidationException("collection is required.");
        if (form.Files.Count == 0)
            throw new ApiValidationException("At least one image file is required.");
        if (form.Files.Count > media.MaxBatchFiles)
            throw new ApiValidationException($"Media import batch exceeds MaxBatchFiles ({media.MaxBatchFiles}).");
        var batchBytes = form.Files.Sum(x => x.Length);
        if (batchBytes > media.MaxBatchBytes)
            throw new ApiValidationException($"Media import batch exceeds MaxBatchBytes ({media.MaxBatchBytes}).");
        return (collection, label);
    }
}
