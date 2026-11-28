const siteNav = document.querySelector('.site-nav');

if (siteNav) {
  const menus = [...siteNav.querySelectorAll('.site-nav-menu')];
  const closeMenus = () => {
    for (const menu of menus) menu.open = false;
  };

  document.addEventListener('click', event => {
    if (!(event.target instanceof Element)) return;
    if (!event.target.closest('.site-nav-menu') || event.target.closest('a')) closeMenus();
  });

  document.addEventListener('keydown', event => {
    if (event.key !== 'Escape') return;
    const menu = menus.find(item => item.open);
    if (!menu) return;
    menu.open = false;
    if (menu.contains(document.activeElement)) menu.querySelector('summary').focus();
  });
}
