import { render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import CommercialDeliveryPanel from '../components/CommercialDeliveryPanel';
import EngineeringTemplatePanel from '../components/EngineeringTemplatePanel';
import { I18nProvider } from '../i18n/provider';

const apiJsonMock = vi.fn();

if (typeof globalThis.ResizeObserver === 'undefined') {
  globalThis.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
}

vi.mock('../services/apiClient', () => ({
  apiJson: (...args: unknown[]) => apiJsonMock(...args),
}));

describe('CommercialDelivery & EngineeringTemplate Panels', () => {
  beforeEach(() => {
    apiJsonMock.mockReset();
    apiJsonMock.mockImplementation(async (url: string) => {
      if (url === '/api/system/components') {
        return {
          product: 'VisionStudio',
          apiVersion: '0.63.0',
          engineVersion: '0.63.0',
          runtimeOs: 'Windows',
          frameworkDescription: '.NET 10',
          targetDbSchemaVersion: 53,
          currentDbSchemaVersion: 53,
          dbSchemaUpToDate: true,
          hasReleaseManifest: true,
          hasChecksums: true,
          hasSignature: true,
          hasSbom: true,
          components: [{ name: 'VisionStudio.Api', version: '0.63.0', kind: 'Assembly', sha256: 'abc', status: 'Loaded' }],
        };
      }
      if (url === '/api/license/fingerprint') {
        return { fingerprint: 'fp-1234567890abcdef', machineName: 'IPC-01', osDescription: 'Windows', signals: [] };
      }
      if (url === '/api/license/status') {
        return {
          effectiveMode: 'Strict',
          present: true,
          valid: true,
          expired: false,
          revoked: false,
          fingerprintMatched: true,
          currentFingerprint: 'fp-1234567890abcdef',
          licenseId: 'LIC-001',
          customer: 'Customer A',
          tier: 'Enterprise',
          expiresAt: '2027-12-31T00:00:00Z',
          daysUntilExpiry: 365,
          expiryWarning: false,
          entitledFeatures: ['*'],
          entitledNodeTypes: ['*'],
          entitledPackages: ['*'],
        };
      }
      if (url === '/api/license/revocations') return [];
      if (url.startsWith('/api/license/audit')) return [];
      if (url === '/api/templates') {
        return [{ id: 'tmpl-1', name: 'Standard AOI', description: 'AOI', category: 'AOI', latestVersion: 1, updatedAt: '2026-12-25T00:00:00Z', createdBy: 'engineer' }];
      }
      return {};
    });
  });

  it('renders CommercialDeliveryPanel with fingerprint and license status', async () => {
    render(
      <I18nProvider>
        <CommercialDeliveryPanel />
      </I18nProvider>
    );

    await waitFor(() => {
      expect(screen.getByText('LIC-001')).toBeTruthy();
      expect(screen.getByText('fp-1234567890abcdef')).toBeTruthy();
    });
  });

  it('renders EngineeringTemplatePanel with template list', async () => {
    render(
      <I18nProvider>
        <EngineeringTemplatePanel />
      </I18nProvider>
    );

    await waitFor(() => {
      expect(screen.getByText('Standard AOI')).toBeTruthy();
    });
  });
});
