import type { FormInstance } from 'antd';
import { Alert, Button, Form, Input, InputNumber, Select, Space, Table, Tag, Typography } from 'antd';
import type { CameraAdapterDescriptor, CameraDiscoveredDevice } from '../domain/types';
import { useI18n } from '../i18n/provider';

export type VendorRegisterValues = {
  driver: string;
  id: string;
  name?: string;
  serialNumber?: string;
  userDefinedName?: string;
  deviceKey?: string;
  ringCapacity?: number;
};

export type FileRegisterValues = { id: string; name?: string; source: string };

export type CameraRegistrationTabProps = {
  busy?: string;
  adapters: CameraAdapterDescriptor[];
  discoverDriver: string;
  setDiscoverDriver: (value: string) => void;
  setDiscovered: (value: CameraDiscoveredDevice[]) => void;
  setSelectedDiscovered: (value?: CameraDiscoveredDevice) => void;
  discoverVendor: () => void | Promise<void>;
  discovered: CameraDiscoveredDevice[];
  selectDiscovered: (device: CameraDiscoveredDevice) => void;
  selectedDiscovered?: CameraDiscoveredDevice;
  vendorForm: FormInstance;
  registerVendor: (values: VendorRegisterValues) => void | Promise<void>;
  form: FormInstance;
  registerFile: (values: FileRegisterValues) => void | Promise<void>;
  sourceOptions: { value: string; label: string }[];
};

/** 「设备注册」标签页：厂商 SDK 发现 + 厂商相机注册 + 沙箱文件相机注册。 */
export default function CameraRegistrationTab(props: CameraRegistrationTabProps) {
  const {
    busy, adapters, discoverDriver, setDiscoverDriver, setDiscovered, setSelectedDiscovered,
    discoverVendor, discovered, selectDiscovered, selectedDiscovered, vendorForm, registerVendor,
    form, registerFile, sourceOptions,
  } = props;
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return (
    <>
<Typography.Title level={5}>{text('厂商相机', 'Vendor cameras')}</Typography.Title>
<Alert type="info" showIcon title={text('运行时加载的 SDK 适配器', 'SDK adapters loaded at runtime')} description={text('Basler pylon 和 Hikrobot MVS 将通过本机已安装的 SDK 进行发现。VisionStudio 不会重新分发厂商 DLL。', 'Basler pylon and Hikrobot MVS are discovered through the SDKs installed on this machine. VisionStudio does not redistribute vendor DLLs.')} style={{ marginBottom: 10 }} />
<Space wrap style={{ marginBottom: 8 }}>
  {adapters.map((adapter) => <Tag key={adapter.driver} color={adapter.isSdkAvailable ? 'green' : 'red'}>{adapter.vendor}{text('：', ': ')}{adapter.isSdkAvailable ? text('SDK 已就绪', 'SDK ready') : text('SDK 不可用', 'SDK unavailable')}</Tag>)}
</Space>
<div className="media-filter-row">
  <Select value={discoverDriver} onChange={(value) => { setDiscoverDriver(value); setDiscovered([]); setSelectedDiscovered(undefined); }} options={adapters.map((x) => ({ value: x.driver, label: `${x.vendor} · ${x.driver}`, disabled: !x.isSdkAvailable }))} />
  <Button loading={busy === 'discover-vendor'} onClick={discoverVendor}>{text('发现设备', 'Discover devices')}</Button>
</div>
{adapters.find((x) => x.driver === discoverDriver && !x.isSdkAvailable)?.sdkError && <Alert type="warning" showIcon title={adapters.find((x) => x.driver === discoverDriver)?.sdkError} style={{ marginBottom: 8 }} />}
<Table<CameraDiscoveredDevice> size="small" rowKey="deviceKey" dataSource={discovered} pagination={{ pageSize: 4, size: 'small' }} onRow={(row) => ({ onClick: () => selectDiscovered(row) })} rowClassName={(row) => row.deviceKey === selectedDiscovered?.deviceKey ? 'camera-selected-row' : ''} columns={[
  { title: text('厂商', 'Vendor'), dataIndex: 'vendor', width: 82 }, { title: text('型号', 'Model'), dataIndex: 'model', width: 145 }, { title: text('序列号', 'Serial number'), dataIndex: 'serialNumber', width: 145 },
  { title: text('名称 / IP', 'Name / IP'), render: (_: unknown, row) => row.userDefinedName || row.ipAddress || '—', ellipsis: true }, { title: text('传输层', 'Transport'), dataIndex: 'transport', width: 70 }
]} />
{selectedDiscovered && <Form form={vendorForm} layout="vertical" onFinish={registerVendor}>
  <Form.Item name="driver" hidden><Input /></Form.Item><Form.Item name="serialNumber" hidden><Input /></Form.Item><Form.Item name="userDefinedName" hidden><Input /></Form.Item><Form.Item name="deviceKey" hidden><Input /></Form.Item>
  <div className="camera-file-form"><Form.Item label={text('运行时 ID', 'Runtime ID')} name="id" rules={[{ required: true }]}><Input /></Form.Item><Form.Item label={text('名称', 'Name')} name="name"><Input /></Form.Item></div>
  <Form.Item label={text('环形缓冲区容量', 'Ring buffer capacity')} name="ringCapacity"><InputNumber min={2} max={64} style={{ width: '100%' }} /></Form.Item>
  <Button type="primary" htmlType="submit" loading={busy === 'register-vendor'}>{text('注册', 'Register')} {selectedDiscovered.vendor} {text('相机', 'camera')}</Button>
</Form>}

<Typography.Title level={5}>{text('注册文件相机', 'Register file camera')}</Typography.Title>
<Alert type="info" showIcon title={text('仅支持沙箱媒体来源', 'Sandbox media sources only')} description={text('文件相机接受媒体库中的 media:// 引用。绝对主机路径、UNC 路径和 ../ 路径跳转均会被拒绝。', 'File cameras accept media:// references from the media library. Absolute host paths, UNC paths, and ../ traversal are rejected.')} style={{ marginBottom: 10 }} />
<Form form={form} layout="vertical" onFinish={registerFile} initialValues={{ id: 'file-1', name: 'File Camera 1' }}>
  <div className="camera-file-form"><Form.Item label={text('编号', 'ID')} name="id" rules={[{ required: true }]}><Input /></Form.Item><Form.Item label={text('名称', 'Name')} name="name"><Input /></Form.Item></div>
  <Form.Item label={text('媒体集合或图像', 'Media set or image')} name="source" rules={[{ required: true }]}><Select showSearch options={sourceOptions} placeholder={text('media://offline 或已导入的图像', 'media://offline or an imported image')} /></Form.Item>
  <Button htmlType="submit" loading={busy === 'register'}>{text('注册', 'Register')}</Button>
</Form>

    </>
  );
}
