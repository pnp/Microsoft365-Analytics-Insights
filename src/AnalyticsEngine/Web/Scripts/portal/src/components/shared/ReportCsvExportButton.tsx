import { Menu, MenuItem, MenuList, MenuPopover, MenuTrigger, SplitButton } from '@fluentui/react-components';
import { ArrowDownload16Regular } from '@fluentui/react-icons';
import { useI18n } from '../../i18n';

export type ExportReportCsv = (excelLocale?: string) => void;

export default function ReportCsvExportButton({ label, disabled, onExport }: {
  label: string;
  disabled: boolean;
  onExport: ExportReportCsv;
}) {
  const { t, locale } = useI18n();

  return (
    <Menu positioning="below-end">
      <MenuTrigger disableButtonEnhancement>
        {(triggerProps) => (
          <SplitButton
            appearance="subtle"
            size="small"
            icon={<ArrowDownload16Regular />}
            disabledFocusable={disabled}
            primaryActionButton={{ onClick: () => onExport() }}
            menuButton={{ ...triggerProps, 'aria-label': t('common.csv.exportOptions') }}
          >
            {label}
          </SplitButton>
        )}
      </MenuTrigger>
      <MenuPopover>
        <MenuList>
          <MenuItem onClick={() => onExport(locale)}>{t('common.csv.exportExcel')}</MenuItem>
        </MenuList>
      </MenuPopover>
    </Menu>
  );
}
