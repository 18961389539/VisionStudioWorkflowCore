// 单元测试默认按中文渲染：预装 zh 词表，否则组件断言会看到英文回落。
// 生产环境由 main.tsx 首屏 / I18nProvider 切换语言时按需加载同一份词表。
import './i18n/catalog.zh';
import { configure } from '@testing-library/react';

// jsdom 未实现 matchMedia；antd 的响应式观察器（Table/Grid 等）在挂载时会调用。
// 统一提供空实现，避免各测试文件重复桩或直接抛 "window.matchMedia is not a function"。
if (typeof window.matchMedia !== 'function') {
  Object.defineProperty(window, 'matchMedia', {
    writable: true,
    value: (query: string): MediaQueryList => ({
      matches: false,
      media: query,
      onchange: null,
      addListener: () => {},
      removeListener: () => {},
      addEventListener: () => {},
      removeEventListener: () => {},
      dispatchEvent: () => false,
    }),
  });
}

// 覆盖率插桩 + 4 worker 满载时，测试库默认 1s 的异步等待会偶发超时（securityGate、jobPanel 等）。
// 统一放宽到 5s：断言口径不变，只是给满载调度留余量。
configure({ asyncUtilTimeout: 5000 });
// 测试模块在顶层同步读取 fallbackCatalogRaw（目录断言覆盖率很高），因此在这里同步安装；
// 生产包不再静态 import 这份 1.65 MB 快照，改由 catalog.loadFallbackCatalog 动态加载。
import generatedCatalog from './generated/catalog.generated.json';
import { installFallbackCatalog, type GeneratedCatalogDocument } from './domain/catalog';

installFallbackCatalog(generatedCatalog as unknown as GeneratedCatalogDocument);
