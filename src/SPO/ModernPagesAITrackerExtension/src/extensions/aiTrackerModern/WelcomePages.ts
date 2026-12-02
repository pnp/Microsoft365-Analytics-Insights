export class WelcomePages {
  private readonly requests = new Map<string, Promise<string | undefined>>();

  public get(webUrl: string): Promise<string | undefined> {
    let request = this.requests.get(webUrl);
    if (!request) {
      request = this.load(webUrl).then(result => {
        if (!result) this.requests.delete(webUrl);
        return result;
      });
      this.requests.set(webUrl, request);
    }
    return request;
  }

  private async load(webUrl: string): Promise<string | undefined> {
    const controller = new AbortController();
    const timeout = window.setTimeout(() => controller.abort(), 10000);
    try {
      const web = new URL(webUrl.replace(/\/$/, '') + '/');
      if (web.origin !== window.location.origin) return undefined;
      const response = await fetch(new URL('_api/web/rootfolder?$select=WelcomePage', web).href, {
        credentials: 'same-origin', redirect: 'error', signal: controller.signal,
        headers: { Accept: 'application/json;odata=nometadata' }
      });
      if (!response.ok) return undefined;
      const data = await response.json() as { WelcomePage?: unknown };
      if (typeof data.WelcomePage !== 'string' || !data.WelcomePage) return undefined;
      const welcome = new URL(data.WelcomePage, web);
      if (welcome.origin === web.origin && !welcome.hash &&
          decodeURIComponent(welcome.pathname).toLowerCase().indexOf(decodeURIComponent(web.pathname).toLowerCase()) === 0) {
        return welcome.href;
      }
    } catch { return undefined; }
    finally { window.clearTimeout(timeout); }
    return undefined;
  }
}
