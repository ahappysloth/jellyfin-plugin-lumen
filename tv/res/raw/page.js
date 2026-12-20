(() => {
  if (document.querySelector('.lmn-starting,[role=dialog],[role=alertdialog],[role=menu],[role=listbox],.dialog.opened'))
    return 'overlay';
  const classes = document.documentElement.classList;
  if (classes.contains('lmn-signin')) return 'login';
  // Lumen shares Jellyfin's home hash with Favorites, History, Requests, charts and catalog details.
  if (classes.contains('lmn-active')) return classes.contains('lmn-route-home') ? 'home' : 'other';
  return /^#\/home(?:\?tab=0)?$/.test(location.hash) ? 'home' : 'other';
})()
