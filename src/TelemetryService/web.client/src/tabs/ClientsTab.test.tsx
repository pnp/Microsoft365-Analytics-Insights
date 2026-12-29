import { FluentProvider, webLightTheme } from '@fluentui/react-components';
import { render, screen, within } from '@testing-library/react';
import { expect, it } from 'vitest';
import type { ClientSummary } from '../types';
import ClientsTab from './ClientsTab';

it('identifies the upload method for each client, independently of build', () => {
    const client: ClientSummary = {
        anonClientId: 'legacy', uploadProtocolVersion: 1, generated: null, buildVersionLabel: null,
        configuredImportsEnabledDescription: null, configuredSolutionsEnabledDescription: null,
        dataPointsFromAITotal: null, rows: 0, totalSpaceMB: 0, tableCount: 0, enabledImports: [],
        annotationDisplayName: 'Contoso old', annotationNotes: null, adoptionGeneratedUtc: null,
        adoptionSuppressed: false, copilotLicensedUsers: null, copilotActiveUsers: null, copilotAdoptionRatePct: null,
    };
    const signed = { ...client, anonClientId: 'signed', uploadProtocolVersion: 2, annotationDisplayName: 'Contoso new' };
    render(<FluentProvider theme={webLightTheme}><ClientsTab clients={[client, signed]} /></FluentProvider>);
    expect(screen.getByRole('columnheader', { name: /Upload method/ })).toBeInTheDocument();
    expect(within(screen.getByRole('row', { name: /Contoso old/ })).getByText('Legacy (v1)')).toBeInTheDocument();
    expect(within(screen.getByRole('row', { name: /Contoso new/ })).getByText('Per-install key (v2)')).toBeInTheDocument();
});
