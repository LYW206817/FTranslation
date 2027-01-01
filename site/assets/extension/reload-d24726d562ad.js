(() => {
      const navigation = performance.getEntriesByType('navigation')[0];
      if (navigation?.type !== 'reload') return;

      // 在场景初始化之前处理刷新，保留直接访问、导航和前进后退的原有行为。
      const restoration = history.scrollRestoration;
      if (restoration) history.scrollRestoration = 'manual';
      if (location.hash) history.replaceState(history.state, '', location.href.split('#')[0]);

      window.addEventListener('pageshow', () => {
        requestAnimationFrame(() => {
          if (!location.hash) {
            const top = { top: 0, left: 0, behavior: 'instant' };
            window.scrollTo(top);
          }
          if (restoration) history.scrollRestoration = restoration;
        });
      }, { once: true });
    })();
