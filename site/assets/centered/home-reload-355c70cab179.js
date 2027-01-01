(() => {
      // 部分浏览器前进、后退时只恢复网址，内层滚动区仍停留在上一个章节。
      window.addEventListener('hashchange', () => {
        const hash = location.hash || '#top';
        const link = Array.from(document.querySelectorAll('.section-nav a')).find(a => a.hash === hash);
        const target = link && document.getElementById(hash.slice(1));
        const page = document.querySelector('.page-scroll');
        if (!target || !page) return;
        const previous = page.scrollTop;
        requestAnimationFrame(() => requestAnimationFrame(() => {
          if ((location.hash || '#top') !== hash || page.scrollTop !== previous) return;
          const rect = target.getBoundingClientRect();
          if (rect.bottom <= 0 || rect.top >= page.clientHeight) {
            target.scrollIntoView({ block: 'start' });
          }
        }));
      });

      const navigation = performance.getEntriesByType('navigation')[0];
      if (navigation?.type !== 'reload') return;

      // 在开场脚本和锚点定位之前处理刷新，保留直接访问、导航和前进后退的原有行为。
      const restoration = history.scrollRestoration;
      if (restoration) history.scrollRestoration = 'manual';
      if (location.hash) history.replaceState(history.state, '', location.href.split('#')[0]);

      window.addEventListener('pageshow', () => {
        requestAnimationFrame(() => {
          if (!location.hash) {
            const top = { top: 0, left: 0, behavior: 'instant' };
            window.scrollTo(top);
            document.querySelector('.page-scroll')?.scrollTo(top);
          }
          if (restoration) history.scrollRestoration = restoration;
        });
      }, { once: true });
    })();
