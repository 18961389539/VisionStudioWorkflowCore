import { describe, expect, it } from 'vitest';
import { ACK_UNDO_WINDOW_MS, alarmGuidance, canUndoAck, localizeAlarmGuidance } from '../domain/alarmGuidance';

describe('告警处置建议', () => {
  it('已知代码返回专属建议与责任角色', () => {
    const guidance = alarmGuidance('PROD-FAULTED');
    expect(guidance.action.zh).toContain('故障保护');
    expect(guidance.role.zh).toBe('操作员 + 设备工程师');

    const english = localizeAlarmGuidance(alarmGuidance(' PROD-SYNC-SKEW '), 'en');
    expect(english.action).toContain('Camera time skew');
    expect(english.role).toBe('Equipment engineer');
  });

  it('未知代码按前缀回落，最后回落到通用建议', () => {
    expect(alarmGuidance('PROD-SYNC-NEW-CODE').action.zh).toContain('多相机同步');
    expect(alarmGuidance('PROD-PTP-NEW-CODE').action.zh).toContain('PTP');
    expect(alarmGuidance('STORAGE-DISK-NEW').action.zh).toContain('存储容量');
    expect(alarmGuidance('PROD-NEW').action.zh).toContain('产线运行异常');
    expect(alarmGuidance('CAMERA-OFFLINE').action.zh).toContain('记录告警代码');
  });
});

describe('误确认撤销窗口', () => {
  const acknowledgedAt = Date.parse('2026-12-01T08:00:00Z');

  it('确认后 2 分钟内允许撤销', () => {
    expect(canUndoAck({ acknowledged: true, acknowledgedAt: new Date(acknowledgedAt).toISOString() }, acknowledgedAt + 60_000)).toBe(true);
  });

  it('超时、缺少时间或未确认时不允许撤销', () => {
    expect(canUndoAck({ acknowledged: true, acknowledgedAt: new Date(acknowledgedAt).toISOString() }, acknowledgedAt + ACK_UNDO_WINDOW_MS + 1)).toBe(false);
    expect(canUndoAck({ acknowledged: true }, acknowledgedAt)).toBe(false);
    expect(canUndoAck({ acknowledged: false, acknowledgedAt: new Date(acknowledgedAt).toISOString() }, acknowledgedAt)).toBe(false);
  });
});
