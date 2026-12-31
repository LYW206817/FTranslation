// 直达内页、节省流量和减少动态效果时直接呈现可操作的首屏。
    if (!location.hash && !matchMedia('(prefers-reduced-motion: reduce), (forced-colors: active)').matches && !navigator.connection?.saveData) {
      document.documentElement.classList.add('opening');
      window.ftOpeningTimer = setTimeout(() => document.documentElement.classList.remove('opening'), 1800);
    }
