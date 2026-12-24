// A plain script in the head, so the chosen theme is on the page before anything is drawn.
(function () {
  try {
    var theme = JSON.parse(localStorage.getItem('suite:theme'));
    if (theme === 'light' || theme === 'dark') document.documentElement.setAttribute('data-theme', theme);
  } catch (e) { /* storage refused: follow the device */ }
})();
