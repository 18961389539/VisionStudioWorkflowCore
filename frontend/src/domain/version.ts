import { version } from '../../package.json';
import { GENERATED_APP_VERSION } from '../generated/version.generated';

/** 产品版本号：单一来源为根目录 version.json（经 scripts/sync-version.mjs 同步到 version.generated.ts 与 package.json），展示时统一按 `V{APP_VERSION}` 格式渲染。 */
export const APP_VERSION = GENERATED_APP_VERSION || version;