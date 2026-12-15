import { isCatalogLoaded, loadCatalog } from './i18n/catalog';
import { DEFAULT_LANGUAGE, detectLanguage, localeFor } from './i18n/languages';
import { setActiveLanguage, translateActive } from './i18n/runtime';

const preferred = detectLanguage();
void loadCatalog(preferred).then(() => {
  const language = isCatalogLoaded(preferred) ? preferred : DEFAULT_LANGUAGE;
  setActiveLanguage(language);
  document.documentElement.lang = localeFor(language);
  document.title = translateActive('app.signIn.title');
  document.querySelector('h1')!.textContent = document.title;
  document.querySelector('p')!.textContent = translateActive('app.signIn.help');
  document.querySelector('a')!.textContent = translateActive('app.signIn.retry');
  document.querySelector('small')!.textContent = translateActive('app.signIn.support');
});
