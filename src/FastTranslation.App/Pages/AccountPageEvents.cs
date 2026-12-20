using System.Windows;

namespace FastTranslation.App.Pages;

/// <summary>缓存的账号页和套餐页只在可见期间接收账号及用量变化。</summary>
internal static class AccountPageEvents
{
    internal static void Bind(FrameworkElement page, AccountCoordinator account,
        Action render, Action renderUsage, Action accountChanged)
    {
        // PageHost 靠 Visibility 换页，单等 Unloaded 会让隐藏页也刷新。用同一对委托处理重入和卸载。
        var subscribed = false;
        Action refresh = () => { if (page.IsVisible) accountChanged(); };
        // 续签可能来自后台线程；排到 UI 后再判断可见性，避免换页后刷错窗口。
        Action dispatch = () => page.Dispatcher.BeginInvoke(refresh);
        page.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is not true)
            {
                Unsubscribe();
                return;
            }

            if (!subscribed)
            {
                account.Changed += dispatch;
                account.UsageRefresh.Changed += renderUsage;
                subscribed = true;
            }
            render();
        };
        page.Unloaded += (_, _) => Unsubscribe();

        void Unsubscribe()
        {
            if (!subscribed) return;
            account.Changed -= dispatch;
            account.UsageRefresh.Changed -= renderUsage;
            subscribed = false;
        }
    }
}
