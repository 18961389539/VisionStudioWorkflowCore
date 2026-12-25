import { Button, InputNumber, Select, Space, Typography } from 'antd';
import type { CalibrationWizardSession } from '../domain/types';
import type { CameraWorkingProfile } from '../domain/cameraIntrinsicsInsights';
import {
  CameraWorkingProfileFields,
  IntrinsicsSolveOptionsFields,
  type IntrinsicsSolveOptions
} from './CameraIntrinsicsInsightsPanel';

type Props = {
  text: (zh: string, en: string) => string;
  busy: boolean;
  enabledCount: number;
  session: CalibrationWizardSession;
  imageWidth: number | null;
  imageHeight: number | null;
  cameraModel: 'pinhole' | 'fisheye' | 'telecentric';
  telecentricMagnification: number;
  telecentricPixelSizeUm: number;
  maxViewRms: number;
  maxPoseViewRms: number;
  maxRms: number;
  insightsOptions: IntrinsicsSolveOptions;
  workingProfile?: CameraWorkingProfile;
  onChangeCameraModel: (next: 'pinhole' | 'fisheye' | 'telecentric') => void;
  onChangeTelecentricParameters: (magnification: number, pixelSizeUm: number) => void;
  onChangeMaxViewRms: (value: number) => void;
  onChangeMaxPoseViewRms: (value: number) => void;
  onChangeMaxRms: (value: number) => void;
  onChangeInsightsOptions: (next: IntrinsicsSolveOptions) => void;
  onChangeWorkingProfile: (next: CameraWorkingProfile | undefined) => void;
  onCalibrate: () => void;
};

export function IntrinsicsModelParamsForm({
  text, busy, enabledCount, session, imageWidth, imageHeight,
  cameraModel, telecentricMagnification, telecentricPixelSizeUm,
  maxViewRms, maxPoseViewRms, maxRms, insightsOptions, workingProfile,
  onChangeCameraModel, onChangeTelecentricParameters, onChangeMaxViewRms,
  onChangeMaxPoseViewRms, onChangeMaxRms, onChangeInsightsOptions,
  onChangeWorkingProfile, onCalibrate
}: Props) {
  return (
    <Space orientation="vertical" size="middle">
      <Space>
        <Select value={cameraModel} onChange={onChangeCameraModel} style={{ width: 220 }} options={[
          { value: 'pinhole', label: text('针孔（JLVision 多项式）', 'Pinhole (JLVision polynomial)') },
          { value: 'fisheye', label: text('鱼眼（OpenCV 四系数）', 'Fisheye (OpenCV 4-coefficient)') },
          { value: 'telecentric', label: text('物方远心（JLVision 多项式）', 'Object-space telecentric (JLVision polynomial)') }
        ]} />
        {cameraModel === 'telecentric' && <>
          <Space.Compact><Space.Addon>{text('镜头倍率', 'Lens magnification')}</Space.Addon><InputNumber min={0.001} max={10} step={0.01} value={telecentricMagnification} onChange={(value) => onChangeTelecentricParameters(Number(value ?? 0.2), telecentricPixelSizeUm)} /></Space.Compact>
          <Space.Compact><Space.Addon>{text('像元尺寸 μm', 'Pixel size μm')}</Space.Addon><InputNumber min={0.1} max={100} step={0.01} value={telecentricPixelSizeUm} onChange={(value) => onChangeTelecentricParameters(telecentricMagnification, Number(value ?? 3.45))} /></Space.Compact>
        </>}
        <Space.Compact><Space.Addon>{text('单视图 RMS 上限', 'Max per-view RMS')}</Space.Addon><InputNumber min={0} max={100} step={0.1} value={maxViewRms} onChange={(v) => onChangeMaxViewRms(Number(v ?? 0))} /></Space.Compact>
        <Space.Compact><Space.Addon>{text('拟合模型单视图 RMS 上限', 'Max fitted-model per-view RMS')}</Space.Addon><InputNumber min={0} max={100} step={0.1} value={maxPoseViewRms} disabled={cameraModel === 'telecentric'} onChange={(v) => onChangeMaxPoseViewRms(Number(v ?? 0))} /></Space.Compact>
        <Space.Compact><Space.Addon>{text('模型 RMS 上限', 'Max model RMS')}</Space.Addon><InputNumber min={0} max={1000} step={0.1} value={maxRms} onChange={(v) => onChangeMaxRms(Number(v ?? 0))} /></Space.Compact>
        <Button type="primary" loading={busy} disabled={enabledCount < 3} onClick={onCalibrate}>{text('运行内参标定', 'Run intrinsic calibration')}</Button>
      </Space>
      <IntrinsicsSolveOptionsFields value={insightsOptions} onChange={onChangeInsightsOptions} viewCount={enabledCount} />
      <CameraWorkingProfileFields value={workingProfile} onChange={onChangeWorkingProfile} lensType={cameraModel}
        defaultWidth={session.imageWidth ?? imageWidth} defaultHeight={session.imageHeight ?? imageHeight}
        telecentricMagnification={telecentricMagnification} telecentricPixelSizeUm={telecentricPixelSizeUm} />
      <Typography.Text type="secondary">{text('0 = 关闭门控。针孔与远心单视图门限采用平面预检；鱼眼采用拟合模型逐视图重投影。远心倍率和像元尺寸初值应来自数据表；远心投影不提供针孔位姿 RMS。',
        '0 disables the gate. Pinhole and telecentric per-view limits use the planar pre-check; fisheye uses per-view reprojection of the fitted model. Initial telecentric magnification and pixel size should come from the datasheets; telecentric projection has no pinhole pose RMS.')}</Typography.Text>
    </Space>
  );
}
