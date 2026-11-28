function openLinkedSkill() {
  const skill = document.getElementById(location.hash.slice(1));
  if (skill?.matches('details.skill')) skill.open = true;
}

openLinkedSkill();
window.addEventListener('hashchange', openLinkedSkill);

for (const button of document.querySelectorAll('[data-copy-skill]')) {
  if (!navigator.clipboard?.writeText) break;

  const skill = button.closest('.skill-body');
  const text = skill.querySelector('.skill-text');
  const status = skill.querySelector('.copy-status');
  button.hidden = false;

  button.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(text.textContent);
      status.textContent = 'Copied. Paste it into your PersonaBot chat.';
    } catch {
      status.textContent = 'Clipboard access was blocked. Select and copy the text below.';
    }
  });
}
