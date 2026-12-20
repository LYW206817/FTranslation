'use strict';

const controls = (() => {
  let openSelect = null;
  let openTrigger = null;

  function selectedLabel(select) {
    return select.selectedOptions[0]?.textContent ?? select.options[0]?.textContent ?? '';
  }

  function closeSelectMenu(restoreFocus = false) {
    const menu = $('select-menu');
    if (!menu) return;
    const trigger = openTrigger;
    menu.classList.add('hidden');
    trigger?.classList.remove('open');
    trigger?.setAttribute('aria-expanded', 'false');
    openSelect = null;
    openTrigger = null;
    if (restoreFocus) trigger?.focus({ preventScroll: true });
  }

  function selectMenu() {
    let menu = $('select-menu');
    if (menu) return menu;
    menu = create('div', 'ft-select-menu hidden');
    menu.id = 'select-menu';
    menu.setAttribute('role', 'listbox');
    // 共享一个弹出层，账号表翻页重建行时不用为每个 select 留一个 body 子节点。
    menu.addEventListener('keydown', (event) => {
      const items = [...menu.querySelectorAll('.ft-select-option')];
      const index = items.indexOf(document.activeElement);
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault();
        const step = event.key === 'ArrowDown' ? 1 : -1;
        const next = items[(index + step + items.length) % items.length];
        next?.focus({ preventScroll: true });
      } else if (event.key === 'Home' || event.key === 'End') {
        event.preventDefault();
        items[event.key === 'Home' ? 0 : items.length - 1]?.focus({ preventScroll: true });
      } else if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        closeSelectMenu(true);
      }
    });
    document.body.append(menu);
    return menu;
  }

  function openSelectMenu(select, trigger) {
    const menu = selectMenu();
    if (openSelect === select && !menu.classList.contains('hidden')) {
      closeSelectMenu();
      return;
    }
    closeSelectMenu();

    openSelect = select;
    openTrigger = trigger;
    menu.replaceChildren();
    [...select.options].forEach((option) => {
      const item = create('button', 'ft-select-option', option.textContent);
      item.type = 'button';
      item.setAttribute('role', 'option');
      item.setAttribute('aria-selected', option.selected ? 'true' : 'false');
      if (option.selected) item.classList.add('selected');
      const check = create('span', 'ft-select-check', '✓');
      item.append(check);
      item.addEventListener('click', () => {
        select.value = option.value;
        select.dispatchEvent(new Event('change', { bubbles: true }));
        closeSelectMenu(true);
      });
      menu.append(item);
    });

    const rect = trigger.getBoundingClientRect();
    // 弹出层挂 body、fixed 定位，避免被 .table-wrap 的横向滚动裁剪；下方放不下时翻到上方。
    const width = Math.min(Math.max(rect.width, 136), window.innerWidth - 16);
    menu.style.width = `${width}px`;
    menu.classList.remove('hidden');
    const height = menu.getBoundingClientRect().height;
    menu.style.left = `${Math.max(8, Math.min(rect.left, window.innerWidth - width - 8))}px`;
    menu.style.top = `${rect.bottom + 4 + height > window.innerHeight - 8 ? Math.max(8, rect.top - height - 4) : rect.bottom + 4}px`;
    trigger.classList.add('open');
    trigger.setAttribute('aria-expanded', 'true');
    const selected = menu.querySelector('.ft-select-option.selected') ?? menu.firstElementChild;
    selected?.focus({ preventScroll: true });
  }

  function enhanceSelect(select) {
    if (select.dataset.enhanced === 'true') return;
    select.dataset.enhanced = 'true';

    // 保留原生 select 作为状态容器，只隐藏、不移除：表单提交、.value 和现有 change 事件路径都不变。
    const wrapper = create('div', 'ft-select');
    const trigger = create('button', 'ft-select-trigger');
    trigger.type = 'button';
    trigger.setAttribute('aria-haspopup', 'listbox');
    trigger.setAttribute('aria-expanded', 'false');
    trigger.setAttribute('aria-controls', 'select-menu');
    const label = create('span', 'ft-select-label', selectedLabel(select));
    trigger.append(label, create('span', 'ft-select-chevron'));

    select.parentNode.insertBefore(wrapper, select);
    wrapper.append(select, trigger);
    select.classList.add('ft-select-native');
    select.tabIndex = -1;
    select.setAttribute('aria-hidden', 'true');
    if (select.getAttribute('aria-label')) {
      trigger.setAttribute('aria-label', select.getAttribute('aria-label'));
    }

    trigger.addEventListener('click', (event) => {
      event.stopPropagation();
      openSelectMenu(select, trigger);
    });
    trigger.addEventListener('keydown', (event) => {
      if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
      event.preventDefault();
      openSelectMenu(select, trigger);
    });
    select.addEventListener('change', () => {
      label.textContent = selectedLabel(select);
    });
  }

  function bindSelectMenu() {
    document.addEventListener('pointerdown', (event) => {
      if (!openSelect && !openTrigger) return;
      const menu = $('select-menu');
      if (menu?.contains(event.target) || openTrigger?.contains(event.target)) return;
      closeSelectMenu();
    });
    document.addEventListener('keydown', (event) => {
      if (event.key === 'Escape') closeSelectMenu(true);
    });
    window.addEventListener('resize', () => closeSelectMenu());
    window.addEventListener('scroll', () => closeSelectMenu(), true);
  }

  // ---------- 对话框 ----------
  // 后台的确认/取消原来用 window.confirm/prompt，样式和页面完全脱节；
  // 这里用同一套卡片样式，并把订单摘要放进确认框，减少点错的可能。
  let dialogClose = null;

  function trapDialogFocus(backdrop, event) {
    if (event.key !== 'Tab') return;
    const items = [...backdrop.querySelectorAll(
      'button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])',
    )].filter((element) => !element.disabled && !element.hidden);
    if (!items.length) {
      event.preventDefault();
      return;
    }
    const first = items[0];
    const last = items[items.length - 1];
    if (!backdrop.contains(document.activeElement)) {
      event.preventDefault();
      (event.shiftKey ? last : first).focus();
    } else if (event.shiftKey && document.activeElement === first) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && document.activeElement === last) {
      event.preventDefault();
      first.focus();
    }
  }

  function dialogButtons(options) {
    const actions = $('dialog-actions');
    actions.replaceChildren();
    const cancel = create('button', 'ghost', options.cancelText || '取消');
    const confirm = create('button', options.danger ? 'danger' : 'primary',
      options.confirmText || '确定');
    cancel.type = 'button';
    confirm.type = 'button';
    if (options.validate) {
      confirm.disabled = true;
      $('dialog-body').onchange = () => { confirm.disabled = !options.validate(); };
    }
    return { actions, cancel, confirm };
  }

  function openDialog(options) {
    if (dialogClose) return Promise.resolve(null);
    return new Promise((resolve) => {
      const backdrop = $('dialog');
      $('dialog-title').textContent = options.title || '';
      $('dialog-body').replaceChildren(...(options.body || []));
      const { actions, cancel, confirm } = dialogButtons(options);

      const previous = document.activeElement;
      // aria-modal 只是告知读屏，浏览器不会真的把背景隔开。对话框打开期间给两个
      // 顶层容器加 inert，Tab 与指针都进不去背景；关闭时按原值恢复。
      const background = [$('app'), $('login')].filter(Boolean);
      const previousInert = background.map((element) => element.inert);
      background.forEach((element) => { element.inert = true; });

      // 焦点陷阱：Tab / Shift+Tab 在对话框内部循环，不能跑到被 inert 的背景里。
      const trapFocus = (event) => trapDialogFocus(backdrop, event);

      const finish = (value) => {
        if (dialogClose !== finish) return;
        dialogClose = null;
        document.removeEventListener('keydown', trapFocus, true);
        background.forEach((element, index) => { element.inert = previousInert[index]; });
        setHidden(backdrop, true);
        $('dialog-body').onchange = null;
        $('dialog-body').replaceChildren();
        $('dialog-actions').replaceChildren();
        previous?.focus?.({ preventScroll: true });
        resolve(value);
      };

      cancel.addEventListener('click', () => finish(null));
      confirm.addEventListener('click', () => {
        const value = options.read ? options.read() : true;
        finish(value === undefined ? true : value);
      });
      actions.append(cancel, confirm);

      dialogClose = finish;
      setHidden(backdrop, false);
      document.addEventListener('keydown', trapFocus, true);
      (options.focus || cancel).focus({ preventScroll: true });
      if (options.focus?.select) options.focus.select();
    });
  }

  function closeDialog(value = null) {
    if (dialogClose) dialogClose(value);
  }

  function bindDialog() {
    $('dialog-close').addEventListener('click', () => closeDialog(null));
    $('dialog').addEventListener('pointerdown', (event) => {
      if (event.target === $('dialog')) closeDialog(null);
    });
    document.addEventListener('keydown', (event) => {
      if (event.key === 'Escape' && dialogClose) {
        event.preventDefault();
        closeDialog(null);
      }
    });
  }

  return { bindSelectMenu, bindDialog, enhanceSelect, closeSelectMenu, openDialog, closeDialog };
})();
