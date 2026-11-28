// Shared by the guides: "You say" bubbles get a Copy button that puts their words on the clipboard.
// Without this script, or in a browser that will not let a page write to the clipboard, the buttons
// stay hidden and the text can still be selected. ?botdebug in the address logs what happens.
(() =>
{
  const debug = new URLSearchParams(location.search).has('botdebug');
  const log = (...args) => { if (debug) console.log('[how-to]', ...args); };
  if (!navigator.clipboard || typeof navigator.clipboard.writeText !== 'function')
  {
    log('no clipboard here; copy buttons stay hidden');
    return;
  }

  function copyFrom(bubble, button)
  {
    log('copyFrom: enter');
    if (!bubble || !button)
    {
      log('copyFrom: no bubble or no button');
      return;
    }
    const words = bubble.querySelector('q');
    if (!words)
    {
      log('copyFrom: the bubble has no words');
      return;
    }
    navigator.clipboard.writeText(words.textContent.trim()).then(() =>
    {
      button.textContent = 'Copied';
      setTimeout(() => { button.textContent = 'Copy'; }, 1600);
      log('copyFrom: copied', words.textContent.length, 'characters');
    }).catch(error => log('copyFrom: the browser refused', String(error)));
    log('copyFrom: exit');
  }

  const bubbles = document.querySelectorAll('.say');
  bubbles.forEach(bubble =>
  {
    const button = bubble.querySelector('.copy');
    if (!button)
    {
      return;
    }
    button.hidden = false;
    button.addEventListener('click', () => copyFrom(bubble, button));
  });
  log('ready:', bubbles.length, 'bubble(s)');
})();
