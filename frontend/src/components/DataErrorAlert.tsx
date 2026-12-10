import { parseProblemMessage } from '../services/apiErrors';
import { useI18n } from '../i18n/provider';
import ProblemAlert from './ProblemAlert';

/**
 * 统一的"加载失败"提示（2026-10-25，2026-12-01 改为结构化错误）。
 *
 * 背景：此前多个面板把 `!response.ok` 当成"没有数据"——`catch { setAssets([]) }`、
 * `if (!response.ok) return;`、`.catch(() => undefined)`——现场把后端故障读成
 * "设备没注册 / 没有标定 / 没有数据集"，进而重复操作。空态与失败态必须在视觉上区分开：
 * 空态用 Empty + 行动按钮，失败用本组件（红色 + 原因 + 下一步 + 重试）。
 * 技术原文、业务码与关联号收进 ProblemAlert 的折叠区，关联号可单独复制。
 */
type Props = {
  /** 出错的数据对象，用于标题：如"标定资产" */
  scope: string;
  /** 失败原因（通常来自 apiErrorMessage / responseErrorMessage） */
  error?: string | null;
  onRetry?: () => void;
  retrying?: boolean;
};

export default function DataErrorAlert({ scope, error, onRetry, retrying = false }: Props) {
  const { lang } = useI18n();
  if (!error) return null;
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return <ProblemAlert
    className="data-error-alert"
    type="error"
    title={`${scope}${text('加载失败', ' failed to load')}`}
    problem={parseProblemMessage(error)}
    onRetry={onRetry}
    retrying={retrying}
  />;
}
