import type { NodeCatalogItem } from '../domain/types';
import { buildNodeGuide } from '../editor/nodeScale';
import { emptyValue, migrationDefaultLine, migrationFrameLine, migrationHeading, migrationUnitLine } from '../i18n/labels/editorScaleCopy';
import { useI18n } from '../i18n/provider';

type Props = {
  item: NodeCatalogItem;
  nodeSchemaVersion?: number | null;
};

export default function NodeGuideView({ item, nodeSchemaVersion }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const guide = buildNodeGuide(item, nodeSchemaVersion);
  const migration = guide.migration;
  return <div className="node-guide">
    {guide.sections.map((section) => <div key={section.key} className="node-usage-row">
      <strong>{text(section.titleZh, section.titleEn)}</strong>
      <span>{lang === 'en' ? section.bodyEn : section.bodyZh}</span>
    </div>)}
    {migration && <div className="node-guide-migration">
      <strong>{text('版本迁移预览', 'Version migration preview')}</strong>
      <span>{migrationHeading(migration.schemaVersion, migration.minRuntimeVersion, migration.algorithmBackend, lang)}</span>
      {migration.advisories.map((line) => <span key={line}>{line}</span>)}
      {migration.defaults.map((change) => <span key={change.parameter}>{migrationDefaultLine(change.parameter, change.from ?? emptyValue(lang), change.to ?? emptyValue(lang), change.reason, lang)}</span>)}
      {migration.units.map((change) => <span key={change.target}>{migrationUnitLine(change.target, change.fromUnit, change.toUnit, change.note, lang)}</span>)}
      {migration.coordinates.map((change) => <span key={`${change.scope}-${change.toFrame}`}>{migrationFrameLine(change.scope, change.fromFrame, change.toFrame, lang)}</span>)}
    </div>}
  </div>;
}
