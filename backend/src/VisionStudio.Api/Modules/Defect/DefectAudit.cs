namespace VisionStudio.Api.Modules.Defect;

public static class DefectAudit
{
    public static readonly ApiAuditDefinition CreateThreshold = new("defect.threshold.create", "defect-threshold");
    public static readonly ApiAuditDefinition ActivateThreshold = new("defect.threshold.activate", "defect-threshold");
    public static readonly ApiAuditDefinition CreateReview = new("defect.review.create", "defect-review");
    public static readonly ApiAuditDefinition DecideReview = new("defect.review.decide", "defect-review");

    public static readonly ApiAuditDefinition CreateDataset = new("validation.dataset.create", "validation-dataset");
    public static readonly ApiAuditDefinition DeleteDataset = new("validation.dataset.delete", "validation-dataset");
    public static readonly ApiAuditDefinition AddDatasetItems = new("validation.dataset.items.add", "validation-dataset");
    public static readonly ApiAuditDefinition UpdateDatasetItem = new("validation.dataset.item.update", "validation-dataset");
    public static readonly ApiAuditDefinition DeleteDatasetItem = new("validation.dataset.item.delete", "validation-dataset");
    public static readonly ApiAuditDefinition StartValidationRun = new("validation.run.start", "validation-run");
    public static readonly ApiAuditDefinition CancelValidationRun = new("validation.run.cancel", "validation-run");
}
