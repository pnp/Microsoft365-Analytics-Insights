import { readFileSync } from 'node:fs';
import { screen } from '@testing-library/dom';
import { afterEach, expect, it, vi } from 'vitest';

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.replaceChildren();
});

it('offers a local sign-in without calling the protected portal when site data is blocked', async () => {
  vi.spyOn(window, 'localStorage', 'get').mockImplementation(() => { throw new DOMException('Blocked'); });
  vi.spyOn(navigator, 'languages', 'get').mockReturnValue(['es-MX']);
  vi.stubGlobal('fetch', vi.fn());
  const page = new DOMParser().parseFromString(readFileSync('sign-in.html', 'utf8'), 'text/html');
  document.body.replaceChildren(...page.body.children);

  await import('./signIn');

  const retry = await screen.findByRole('link', { name: 'Volver a iniciar sesión' });
  expect(retry).toHaveAttribute('href', '/');
  expect(document.documentElement.lang).toBe('es-ES');
  expect(screen.getByRole('heading')).toHaveTextContent('No hemos podido verificar su inicio de sesión');
  expect(fetch).not.toHaveBeenCalled();
});
