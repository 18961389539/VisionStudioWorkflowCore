import { useEffect, useState } from 'react';

export type NetworkStatus = {
  online: boolean;
  offlineSince?: Date;
};

export function useNetworkStatus(): NetworkStatus {
  const [online, setOnline] = useState<boolean>(() =>
    typeof navigator === 'undefined' ? true : navigator.onLine !== false
  );
  const [offlineSince, setOfflineSince] = useState<Date | undefined>(() =>
    typeof navigator !== 'undefined' && navigator.onLine === false ? new Date() : undefined
  );

  useEffect(() => {
    if (typeof window === 'undefined') return;
    const handleOnline = () => {
      setOnline(true);
      setOfflineSince(undefined);
    };
    const handleOffline = () => {
      setOnline(false);
      setOfflineSince((prev) => prev ?? new Date());
    };
    window.addEventListener('online', handleOnline);
    window.addEventListener('offline', handleOffline);
    return () => {
      window.removeEventListener('online', handleOnline);
      window.removeEventListener('offline', handleOffline);
    };
  }, []);

  return { online, offlineSince };
}
