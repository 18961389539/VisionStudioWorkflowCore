namespace VisionStudio.Algorithms.ThreeD;

public sealed record CalibrationQualityReport3D(
    double QualityScore,
    string Grade,
    bool IsProductionReady,
    double TranslationRms,
    double RotationRmsDeg,
    double MaxTranslationError,
    double MaxRotationErrorDeg,
    int UsedSampleCount,
    int RejectedSampleCount,
    double RobotTranslationSpan,
    double? CrossCheckTranslationDelta,
    double? CrossCheckAngleDeltaDeg,
    double EstimatedPoseUncertaintyTranslation,
    double EstimatedPoseUncertaintyRotationDeg,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Recommendations);

public sealed record ThreeDUncertaintyReport(
    double CombinedStandardUncertainty,
    double ExpandedUncertainty,
    double CoverageFactor,
    string Unit,
    double SensorNoiseSigma,
    double RegistrationSigma,
    double CalibrationSigma,
    double RepeatabilitySigma,
    double SensorContributionRatio,
    double RegistrationContributionRatio,
    double CalibrationContributionRatio,
    double RepeatabilityContributionRatio,
    string UncertaintyKind);

public static class ThreeDUncertaintyAndCalibration
{
    public static CalibrationQualityReport3D BuildHandEyeQualityReport(
        double translationRms,
        double rotationRmsDeg,
        double maxTranslationError,
        double maxRotationErrorDeg,
        double robotTranslationSpan,
        int usedSampleCount,
        int rejectedSampleCount,
        double? crossCheckTranslationDelta = null,
        double? crossCheckAngleDeltaDeg = null,
        string? unitWarning = null)
    {
        var warnings = new List<string>();
        var recommendations = new List<string>();

        if (!string.IsNullOrWhiteSpace(unitWarning))
            warnings.Add(unitWarning);

        if (usedSampleCount < 8)
        {
            warnings.Add($"Only {usedSampleCount} pose pairs used; >=10 diverse poses are recommended for robust 3D hand-eye calibration.");
            recommendations.Add("Collect additional calibration poses covering varied pitch/roll/yaw rotations.");
        }

        if (rejectedSampleCount > 0)
            warnings.Add($"{rejectedSampleCount} outlier pose pair(s) were rejected during iterative screening.");

        var span = Math.Max(1.0, robotTranslationSpan);
        var relTransRms = translationRms / span;
        if (relTransRms > 0.02)
        {
            warnings.Add($"Translation RMS ({translationRms:0.####}) is {relTransRms:P2} of robot translation span ({robotTranslationSpan:0.####}).");
            recommendations.Add("Verify robot TCP accuracy, target detection repeatability, and consistent translation units.");
        }

        if (rotationRmsDeg > 1.0)
        {
            warnings.Add($"Rotation RMS ({rotationRmsDeg:0.###} deg) exceeds 1.0 deg.");
            recommendations.Add("Check camera-target PnP stability and robot joint backlash.");
        }

        if (crossCheckTranslationDelta is { } ccTrans && ccTrans > Math.Max(0.5, translationRms * 3.0))
        {
            warnings.Add($"Cross-check solver translation delta ({ccTrans:0.####}) diverges from primary solver.");
            recommendations.Add("Increase rotation diversity across at least two non-parallel axes.");
        }

        if (crossCheckAngleDeltaDeg is { } ccAng && ccAng > Math.Max(0.5, rotationRmsDeg * 3.0))
        {
            warnings.Add($"Cross-check solver angle delta ({ccAng:0.###} deg) diverges from primary solver.");
            recommendations.Add("Ensure robot motions include sufficient rotation (>15 deg) around multiple axes.");
        }

        // Composite score 0..1
        var transScore = Math.Exp(-translationRms / Math.Max(0.5, span * 0.01));
        var rotScore = Math.Exp(-rotationRmsDeg / 1.5);
        var sampleScore = Math.Clamp((usedSampleCount - 5.0) / 10.0, 0.2, 1.0);
        var crossScore = 1.0;
        if (crossCheckTranslationDelta is { } cct)
            crossScore *= Math.Exp(-cct / Math.Max(1.0, span * 0.02));
        if (crossCheckAngleDeltaDeg is { } cca)
            crossScore *= Math.Exp(-cca / 3.0);

        var qualityScore = Math.Clamp(0.40 * transScore + 0.30 * rotScore + 0.15 * sampleScore + 0.15 * crossScore, 0.0, 1.0);
        var grade = qualityScore >= 0.85 ? "Excellent"
            : qualityScore >= 0.70 ? "Good"
            : qualityScore >= 0.50 ? "Acceptable"
            : "Poor";

        var isProductionReady = qualityScore >= 0.70 && usedSampleCount >= 6 && string.IsNullOrWhiteSpace(unitWarning);
        var dofFactor = usedSampleCount > 6 ? Math.Sqrt((double)usedSampleCount / (usedSampleCount - 6)) : 1.5;
        var estTransUnc = translationRms * dofFactor;
        var estRotUncDeg = rotationRmsDeg * dofFactor;

        return new CalibrationQualityReport3D(
            QualityScore: Math.Round(qualityScore, 4),
            Grade: grade,
            IsProductionReady: isProductionReady,
            TranslationRms: translationRms,
            RotationRmsDeg: rotationRmsDeg,
            MaxTranslationError: maxTranslationError,
            MaxRotationErrorDeg: maxRotationErrorDeg,
            UsedSampleCount: usedSampleCount,
            RejectedSampleCount: rejectedSampleCount,
            RobotTranslationSpan: robotTranslationSpan,
            CrossCheckTranslationDelta: crossCheckTranslationDelta,
            CrossCheckAngleDeltaDeg: crossCheckAngleDeltaDeg,
            EstimatedPoseUncertaintyTranslation: estTransUnc,
            EstimatedPoseUncertaintyRotationDeg: estRotUncDeg,
            Warnings: warnings,
            Recommendations: recommendations);
    }

    public static ThreeDUncertaintyReport Propagate3DUncertainty(
        double sensorNoiseSigma,
        double registrationRmse,
        int registrationInlierCount,
        double calibrationTranslationRms = 0,
        double calibrationRotationRmsDeg = 0,
        double leverArm = 100.0,
        double repeatabilitySigma = 0,
        double coverageFactor = 2.0,
        string unit = "mm")
    {
        var sSensor = Math.Max(0, double.IsFinite(sensorNoiseSigma) ? sensorNoiseSigma : 0);
        var sReg = registrationRmse > 0 && double.IsFinite(registrationRmse)
            ? registrationRmse / Math.Sqrt(Math.Max(1, registrationInlierCount))
            : 0;
        var rotRad = Math.Max(0, double.IsFinite(calibrationRotationRmsDeg) ? calibrationRotationRmsDeg : 0) * Math.PI / 180.0;
        var calTrans = Math.Max(0, double.IsFinite(calibrationTranslationRms) ? calibrationTranslationRms : 0);
        var arm = Math.Max(0, double.IsFinite(leverArm) ? leverArm : 0);
        var sCal = Math.Sqrt(calTrans * calTrans + Math.Pow(arm * Math.Sin(rotRad), 2));
        var sRep = Math.Max(0, double.IsFinite(repeatabilitySigma) ? repeatabilitySigma : 0);

        var varSensor = sSensor * sSensor;
        var varReg = sReg * sReg;
        var varCal = sCal * sCal;
        var varRep = sRep * sRep;
        var totalVar = varSensor + varReg + varCal + varRep;
        var combined = Math.Sqrt(totalVar);
        var k = coverageFactor > 0 && double.IsFinite(coverageFactor) ? coverageFactor : 2.0;
        var expanded = k * combined;

        var invTotal = totalVar > 1e-18 ? 1.0 / totalVar : 0;
        return new ThreeDUncertaintyReport(
            CombinedStandardUncertainty: combined,
            ExpandedUncertainty: expanded,
            CoverageFactor: k,
            Unit: unit,
            SensorNoiseSigma: sSensor,
            RegistrationSigma: sReg,
            CalibrationSigma: sCal,
            RepeatabilitySigma: sRep,
            SensorContributionRatio: varSensor * invTotal,
            RegistrationContributionRatio: varReg * invTotal,
            CalibrationContributionRatio: varCal * invTotal,
            RepeatabilityContributionRatio: varRep * invTotal,
            UncertaintyKind: "AlgorithmEstimate");
    }
}
