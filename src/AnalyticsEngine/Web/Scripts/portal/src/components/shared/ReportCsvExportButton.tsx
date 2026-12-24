import { Menu, MenuItem, MenuList, MenuPopover, MenuTrigger, SplitButton, type SplitButtonProps } from '@fluentui/react-components';
import { ArrowDownload16Regular } from '@fluentui/react-icons';
import { useI18n } from '../../i18n';

export type ExportReportCsv = (excelLocale?: string) => void;

export default function ReportCsvExportButton({
  label, disabled = false, appearance = 'subtle', size = 'small', description, distinguishOptions, ...action
}: {
  label: string;
  disabled?: boolean;
  appearance?: SplitButtonProps['appearance'];
  size?: SplitButtonProps['size'];
  description?: string;
  distinguishOptions?: boolean;
} & ({ onExport: ExportReportCsv } | { exportUrl: (excelLocale?: string) => string })) {
  const { t, locale } = useI18n();

  return (
    <Menu positioning="below-end">
      <MenuTrigger disableButtonEnhancement>
        {(triggerProps) => (
          <SplitButton
            appearance={appearance}
            size={size}
            icon={<ArrowDownload16Regular />}
            disabledFocusable={disabled}
            primaryActionButton={{
              'aria-description': description,
              ...('onExport' in action
                ? { onClick: () => action.onExport() }
                : { as: 'a' as const, href: action.exportUrl() }),
            }}
            menuButton={{
              ...triggerProps,
              'aria-label': distinguishOptions ? t('common.csv.exportOptionsFor', { label }) : t('common.csv.exportOptions'),
            }}
          >
            {label}
          </SplitButton>
        )}
      </MenuTrigger>
      <MenuPopover>
        <MenuList>
          <MenuItem onClick={() => {
            if ('onExport' in action) action.onExport(locale);
            else window.location.assign(action.exportUrl(locale));
          }}>{t('common.csv.exportExcel')}</MenuItem>
        </MenuList>
      </MenuPopover>
    </Menu>
  );
}
