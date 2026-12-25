import { useEffect, useState } from 'react';

export type MonitorConnectionState = 'connected' | 'connecting' | 'reconnecting' | 'disconnected';

export type MonitorConnectionInfo = {
  state: MonitorConnectionState;
  retryAttempt: number;
  lastConnectedAt?: Date;
};

let connectionInfo: MonitorConnectionInfo = { state: 'disconnected', retryAttempt: 0 };
const connectionListeners = new Set<(info: MonitorConnectionInfo) => void>();
let reconnectHandler: (() => void) | undefined;

export function publishMonitorConnectionInfo(next: MonitorConnectionInfo) {
  connectionInfo = next;
  connectionListeners.forEach((listener) => listener(next));
}

export function setMonitorReconnectHandler(handler: (() => void) | undefined) {
  reconnectHandler = handler;
}

export function reconnectMonitorStream() {
  reconnectHandler?.();
}

export function useMonitorConnectionState(): MonitorConnectionInfo {
  const [info, setInfo] = useState<MonitorConnectionInfo>(() => connectionInfo);
  useEffect(() => {
    connectionListeners.add(setInfo);
    setInfo(connectionInfo);
    return () => {
      connectionListeners.delete(setInfo);
    };
  }, []);
  return info;
}
