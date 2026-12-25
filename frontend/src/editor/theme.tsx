import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { ConfigProvider, theme } from 'antd';
import zhCN from 'antd/locale/zh_CN';
import enUS from 'antd/locale/en_US';
import { useI18n } from '../i18n/provider';
import { STORAGE_KEYS, readStored, writeStored } from '../services/storage';

export type ThemeMode = 'dark' | 'light' | 'high-contrast';
export type FontScale = 'normal' | 'large' | 'xlarge';

type ThemeContextValue = {
  mode: ThemeMode;
  setMode: (mode: ThemeMode) => void;
  toggle: () => void;
  fontScale: FontScale;
  setFontScale: (scale: FontScale) => void;
  touchMode: boolean;
  setTouchMode: (enabled: boolean) => void;
  toggleTouchMode: () => void;
};

const ThemeContext = createContext<ThemeContextValue>({
  mode: 'dark',
  setMode: () => undefined,
  toggle: () => undefined,
  fontScale: 'normal',
  setFontScale: () => undefined,
  touchMode: false,
  setTouchMode: () => undefined,
  toggleTouchMode: () => undefined
});

function readStoredMode(): ThemeMode {
  const stored = readStored(STORAGE_KEYS.themeMode);
  if (stored === 'light' || stored === 'high-contrast') return stored;
  return 'dark';
}

function readStoredFontScale(): FontScale {
  const stored = readStored(STORAGE_KEYS.fontScale);
  if (stored === 'large' || stored === 'xlarge') return stored;
  return 'normal';
}

function readStoredTouchMode(): boolean {
  const stored = readStored(STORAGE_KEYS.touchMode);
  if (stored === '1' || stored === 'true') return true;
  if (stored === '0' || stored === 'false') return false;
  if (typeof window !== 'undefined' && typeof window.matchMedia === 'function') {
    return window.matchMedia('(pointer: coarse)').matches;
  }
  return false;
}

function applyAccessibilityAttributes(mode: ThemeMode, fontScale: FontScale, touchMode: boolean) {
  if (typeof document === 'undefined') return;
  document.documentElement.dataset.vsTheme = mode;
  document.documentElement.dataset.vsFontScale = fontScale;
  if (touchMode) document.documentElement.dataset.vsTouch = 'true';
  else delete document.documentElement.dataset.vsTouch;
}

const FONT_SIZE_BY_SCALE: Record<FontScale, number> = {
  normal: 13,
  large: 16,
  xlarge: 19
};

const ANT_THEME_TOKENS: Record<ThemeMode, Record<string, string | number>> = {
  dark: {
    borderRadius: 6,
    fontSize: 13,
    colorPrimary: '#5d94d7',
    colorInfo: '#71a8ee',
    colorSuccess: '#4f9d69',
    colorWarning: '#e3a04a',
    colorError: '#e64b59',
    colorBgLayout: '#11151b',
    colorBgContainer: '#171c23',
    colorBgElevated: '#181d25',
    colorBorder: '#2a313c',
    colorBorderSecondary: '#242b34',
    colorText: '#d8dee9',
    colorTextSecondary: '#aeb9c7'
  },
  light: {
    borderRadius: 6,
    fontSize: 13,
    colorPrimary: '#1668dc',
    colorInfo: '#0958d9',
    colorSuccess: '#2f7d4a',
    colorWarning: '#9a5b00',
    colorError: '#c62828',
    colorBgLayout: '#f4f6f9',
    colorBgContainer: '#ffffff',
    colorBgElevated: '#ffffff',
    colorBorder: '#d7dde5',
    colorBorderSecondary: '#e8ecf1',
    colorText: '#1f2328',
    colorTextSecondary: '#3f4753'
  },
  'high-contrast': {
    borderRadius: 4,
    fontSize: 14,
    colorPrimary: '#66d9ff',
    colorInfo: '#66d9ff',
    colorSuccess: '#00e676',
    colorWarning: '#ffd600',
    colorError: '#ff6b6b',
    colorBgLayout: '#000000',
    colorBgContainer: '#0a0a0a',
    colorBgElevated: '#111111',
    colorBorder: '#ffffff',
    colorBorderSecondary: '#b8c4d4',
    colorText: '#ffffff',
    colorTextSecondary: '#f0f4f8'
  }
};

export function ThemeProvider({ children }: { children: ReactNode }) {
  // antd 内置文案跟随界面语言（分页、日期、空态、Select 无数据…）。此前固定 zhCN，
  // 英文界面里这些角落仍是中文（2026-10-25 接线）。
  const { lang } = useI18n();
  const [mode, setMode] = useState<ThemeMode>(() => readStoredMode());
  const [fontScale, setFontScale] = useState<FontScale>(() => readStoredFontScale());
  const [touchMode, setTouchMode] = useState<boolean>(() => readStoredTouchMode());

  useEffect(() => {
    applyAccessibilityAttributes(mode, fontScale, touchMode);
    writeStored(STORAGE_KEYS.themeMode, mode);
    writeStored(STORAGE_KEYS.fontScale, fontScale);
    writeStored(STORAGE_KEYS.touchMode, touchMode ? '1' : '0');
  }, [mode, fontScale, touchMode]);

  const toggle = useCallback(() => setMode((current) => (current === 'dark' ? 'light' : 'dark')), []);
  const toggleTouchMode = useCallback(() => setTouchMode((current) => !current), []);
  const value = useMemo(
    () => ({ mode, setMode, toggle, fontScale, setFontScale, touchMode, setTouchMode, toggleTouchMode }),
    [mode, toggle, fontScale, touchMode, toggleTouchMode]
  );

  return (
    <ThemeContext.Provider value={value}>
      <ConfigProvider
        locale={lang === 'en' ? enUS : zhCN}
        // antd 默认给两个汉字的按钮中间插空格（"运 行"/"保 存"），那是西文排版习惯；
        // 中文两字词是整体，插空格反而像被拆开。关掉后按钮更紧凑，也便于按名称定位。
        button={{ autoInsertSpace: false }}
        componentSize={touchMode ? 'large' : undefined}
        theme={{
          algorithm: mode === 'light' ? theme.defaultAlgorithm : theme.darkAlgorithm,
          token: {
            ...ANT_THEME_TOKENS[mode],
            fontSize: FONT_SIZE_BY_SCALE[fontScale]
          }
        }}
      >
        {children}
      </ConfigProvider>
    </ThemeContext.Provider>
  );
}

export function useThemeMode() {
  return useContext(ThemeContext);
}

export function useAccessibilitySettings() {
  return useContext(ThemeContext);
}