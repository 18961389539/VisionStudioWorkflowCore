import React, { lazy, Suspense } from 'react';
import ReactDOM from 'react-dom/client';
import './styles/styles.css';
import './styles/workflow-spc.css';
import './styles/debugging.css';
import App from './App';
import SecurityGate from './services/security';
import { ThemeProvider } from './editor/theme';
import { I18nProvider } from './i18n/provider';
import { getInitialLang } from './i18n/lang';
import { hasCatalogData } from './i18n/catalog';
import ErrorBoundary from './components/ErrorBoundary';

const EnglishCoverageNotice = lazy(() => import('./components/EnglishCoverageNotice'));

async function bootstrap() {
  // 中文词表按需加载：英文模式完全不下发；中文首屏先取回词表再挂载，
  // 避免界面先显示英文、chunk 到达后再闪成中文。
  if (getInitialLang() === 'zh' && !hasCatalogData()) {
    try { await import('./i18n/catalog.zh'); } catch { /* chunk 不可用时回落英文原文 */ }
  }

  ReactDOM.createRoot(document.getElementById('root')!).render(
    <React.StrictMode>
      <ErrorBoundary>
        {/* I18nProvider 在 ThemeProvider 外层：antd 的内置文案（分页、日期、空态）要跟随当前语言 */}
        <I18nProvider>
          <ThemeProvider>
            <Suspense fallback={null}><EnglishCoverageNotice /></Suspense>
            <SecurityGate><App /></SecurityGate>
          </ThemeProvider>
        </I18nProvider>
      </ErrorBoundary>
    </React.StrictMode>
  );
}

void bootstrap();
