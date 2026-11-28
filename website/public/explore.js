// "Pick a bot, give it a job": the app's persona selector, as the website's side menu. The closed button and the open
// list look like the app's (PersonaBot.UI/PersonaBotView.Personas.cs): navy, a border in the bot's colour, its
// avatar, its name in its colour, its Linux user, a ▾. Choosing a bot opens its example uses underneath (Education,
// Office work…); choosing one shows what you'd say and what the bot would do. Links like #bots/admin-helper/office
// open straight onto one. On narrow screens the list folds into the button, as a real dropdown.
const BOTS = [
  {
    id: 'website-tester', name: 'Website Tester', user: 'tester', colour: '#F5B21B', avatar: 'brand/avatar-website-tester.svg',
    tagline: 'Tests websites and reports defects with evidence.',
    uses: [
      { id: 'shop', title: 'Online shop checkout', scene: 'Before a big sale, make sure people can actually buy something.',
        say: 'Buy the cheapest item with the test card, then check the confirmation email arrives.',
        does: ['Adds an item to the basket and checks the price and discount', 'Goes through checkout with test details', 'Screenshots every step', 'Reports what broke, with the evidence'] },
      { id: 'accounts', title: 'Sign-up and login', scene: 'The journeys every new customer takes first.',
        say: 'Sign up a new account, log out, reset the password, and log back in.',
        does: ['Creates a test account', 'Follows the reset email link', 'Tries a wrong password on purpose', 'Lists anything confusing or broken'] },
      { id: 'release', title: 'After every release', scene: 'Yesterday it worked. Does it still?',
        say: 'Run yesterday\'s checks again on the new version and tell me what changed.',
        does: ['Repeats the same journeys', 'Compares the results with last time', 'Flags new errors and slow pages'] },
      { id: 'access', title: 'Accessibility check', scene: 'Can everyone use your site, keyboard users included?',
        say: 'Go through the booking form using only the keyboard. Note anything you can\'t reach.',
        does: ['Tabs through every field and button', 'Checks labels and focus', 'Writes up each problem with a screenshot'] }
    ]
  },
  {
    id: 'researcher', name: 'Researcher', user: 'researcher', colour: '#4F8CFF', avatar: 'brand/avatar-researcher.svg',
    tagline: 'Browses, collects sources and summarises with links.',
    uses: [
      { id: 'education', title: 'Education and coursework', scene: 'A head start on an essay or a project.',
        say: 'Find five recent, reliable sources on coral bleaching and summarise each one with a link.',
        does: ['Searches and opens the likely sources', 'Skips the unreliable ones', 'Writes a short summary of each', 'Gives you every link to check'] },
      { id: 'competitors', title: 'Competitors and markets', scene: 'What are the others charging, and for what?',
        say: 'Compare the pricing pages of these four competitors and put it in a table.',
        does: ['Visits each pricing page', 'Lines up the plans and prices', 'Notes what\'s included', 'Saves the table for you'] },
      { id: 'buying', title: 'Buying decisions', scene: 'Twenty tabs of reviews, read for you.',
        say: 'Find a quiet dishwasher under £500 with good reviews. Shortlist three.',
        does: ['Reads specs and reviews', 'Checks prices across shops', 'Explains why each made the list'] },
      { id: 'travel', title: 'Trip planning', scene: 'The fiddly bits of a trip, worked out.',
        say: 'Plan two days in Lisbon. How do I get from the airport by train, and what\'s open on Monday?',
        does: ['Looks up routes and timetables', 'Checks opening times', 'Writes a day-by-day plan with links'] }
    ]
  },
  {
    id: 'admin-helper', name: 'Admin Helper', user: 'helper', colour: '#22C98F', avatar: 'brand/avatar-admin-helper.svg',
    tagline: 'Forms and routine web chores; asks before submitting.',
    uses: [
      { id: 'education', title: 'Education', scene: 'The school office\'s endless forms and bookings.',
        say: 'Fill in the trip consent forms from this spreadsheet. Show me each one before you submit it.',
        does: ['Opens the form for each pupil', 'Copies the details across', 'Stops for your OK before submitting', 'Keeps a list of what\'s done'] },
      { id: 'office', title: 'Office work', scene: 'Your work inbox, cleared the way you would do it: in the browser. If you can do it in a browser, it can learn it.',
        say: 'Sort my inbox: file the newsletters, flag anything from clients, and draft replies for me to check.',
        does: ['Signs in to your webmail in its own browser', 'Files and flags as you asked', 'Drafts replies but never sends them unasked', 'Remembers how, for next time'] },
      { id: 'training', title: 'Employee training', scene: 'New starters, courses and who\'s done what.',
        say: 'Sign the three new starters up for induction training and tell me who\'s overdue on the safety course.',
        does: ['Enrols each person on the training site', 'Checks everyone\'s progress', 'Sends you a list of who needs a nudge'] },
      { id: 'home', title: 'Home admin', scene: 'Renewals, bookings and bills.',
        say: 'Find when the car insurance renews, get three quotes, and show me before you change anything.',
        does: ['Finds the renewal date', 'Fills in the quote forms', 'Compares the prices', 'Waits for your decision'] }
    ]
  },
  {
    id: 'coder', name: 'Coder', user: 'coder', colour: '#9B7BFA', avatar: 'brand/avatar-coder.svg',
    tagline: 'Writes and runs code in the Linux computer.',
    uses: [
      { id: 'tools', title: 'Handy little tools', scene: 'The script you\'ve always meant to write.',
        say: 'Write a script that renames my holiday photos by the date they were taken.',
        does: ['Writes the script in its own machine', 'Tries it on copies first', 'Shows you the result before using it for real'] },
      { id: 'bug', title: 'Fixing a bug', scene: 'Something\'s broken and you\'d like to know why.',
        say: 'The contact form on my site doesn\'t send. Find out why and fix it.',
        does: ['Reproduces the problem', 'Reads the code and the errors', 'Makes the fix and tests it', 'Explains what was wrong'] },
      { id: 'learning', title: 'Learning to code', scene: 'Education: a patient tutor that builds alongside you.',
        say: 'Teach me Python by building a quiz game with me, one step at a time.',
        does: ['Explains each step in plain words', 'Runs the code so you can see it work', 'Sets you small challenges'] },
      { id: 'project', title: 'Starting a project', scene: 'From a blank folder to something that runs.',
        say: 'Set up a small website project with a test that runs on every change.',
        does: ['Creates the project and installs what it needs', 'Adds a first test', 'Leaves notes on how it all fits together'] }
    ]
  },
  {
    id: 'accountant', name: 'Accountant', user: 'accountant', colour: '#14B8A6', avatar: 'brand/avatar-accountant.svg',
    tagline: 'Bookkeeping and sums, always showing the working.',
    uses: [
      { id: 'books', title: 'Bookkeeping', scene: 'Statements into a spreadsheet, without the copy and paste.',
        say: 'Put last month\'s bank statements into the spreadsheet and categorise every line.',
        does: ['Reads each statement', 'Fills in the spreadsheet', 'Categorises the spending', 'Shows the totals and how it got them'] },
      { id: 'expenses', title: 'Receipts and expenses', scene: 'The shoebox of receipts, totted up.',
        say: 'Total my expenses for the quarter from the receipts folder, and show the working.',
        does: ['Reads every receipt', 'Lists each amount and date', 'Adds them up, twice'] },
      { id: 'invoices', title: 'Small business invoices', scene: 'Who you\'ve billed, and who still owes you.',
        say: 'Draft invoices for this month\'s jobs and list who still owes me.',
        does: ['Drafts each invoice for you to check', 'Matches payments against invoices', 'Lists what\'s overdue'] },
      { id: 'budget', title: 'Household budget', scene: 'Where did the money go?',
        say: 'Where did our money go in October? Show it as a chart.',
        does: ['Groups the spending', 'Draws the chart', 'Points out anything unusual'] }
    ]
  },
  {
    id: 'your-own', name: 'Your own', user: 'yours', colour: '#F472B6', avatar: 'brand/avatar-your-own.svg',
    tagline: 'Name it, give it an icon and a job.', isNew: true,
    uses: [
      { id: 'teacher', title: 'Teaching assistant', scene: 'Education: a bot that knows your class and your scheme of work.',
        say: 'Make a ten-question quiz on fractions for Year 5, and a worksheet to go with it.',
        does: ['Follows the instructions you gave it', 'Keeps its files in its own folder', 'Works the way you set it up'] },
      { id: 'social', title: 'Social media helper', scene: 'Posts drafted and scheduled, in your voice.',
        say: 'Draft this week\'s three posts about our new opening hours. I\'ll approve them.',
        does: ['Drafts in the style you described', 'Waits for your approval', 'Posts them in the browser, like you would'] },
      { id: 'recruiter', title: 'Recruitment helper', scene: 'Applications sorted and interviews booked.',
        say: 'Shortlist the applicants who meet the essentials and suggest interview times.',
        does: ['Reads each application against your list', 'Explains each decision', 'Leaves the final say to you'] }
    ]
  }
];

const log = (...args) => { if (window.PB_DEBUG) console.log('[explore]', ...args); };
const root = document.getElementById('bots');
if (!root) throw new Error('explore.js: no #bots section on the page');

const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
const avatar = (bot, size) => { const img = el('img', 'pb-av'); img.src = bot.avatar; img.alt = ''; img.width = img.height = size; return img; };

let current = BOTS[2];          // the Admin Helper, with the office example: the one the site leads with
let currentUse = current.uses[1];
let open = new Set([current.id]);

const selector = root.querySelector('.pb-selector');
const button = root.querySelector('.pb-select');
const list = root.querySelector('.pb-list');
const panel = root.querySelector('.pb-panel');

function drawButton() {
  button.style.setProperty('--c', current.colour);
  button.replaceChildren();
  button.append(avatar(current, 44));
  const words = el('span', 'pb-words');
  words.append(el('span', 'pb-name', current.name), el('span', 'pb-user', current.isNew ? 'a Linux user of its own' : `Linux user ${current.user}`));
  button.append(words, el('span', 'pb-caret', '▾'));
  button.setAttribute('data-bot-say', `This is the bot switcher from the app. You're looking at the ${current.name}.`);
}

function drawList() {
  list.replaceChildren(el('div', 'pb-list-head', 'Personas'));
  for (const bot of BOTS) {
    const item = el('button', 'pb-item' + (bot === current ? ' on' : '') + (bot.isNew ? ' new' : ''));
    item.type = 'button';
    item.style.setProperty('--c', bot.colour);
    item.setAttribute('aria-expanded', open.has(bot.id) ? 'true' : 'false');
    item.setAttribute('data-bot-say', bot.isNew ? 'Make your own bot: a name, a face, a job.' : `${bot.name}: ${bot.tagline} Click to see what it could do.`);
    const words = el('span', 'pb-words');
    words.append(el('span', 'pb-name', bot.name + (bot === current ? '  ✓' : '')), el('span', 'pb-tag', bot.tagline));
    item.append(avatar(bot, 30), words);
    item.addEventListener('click', () => choose(bot, open.has(bot.id) && bot === current ? null : bot.uses[0], true));
    list.append(item);
    if (!open.has(bot.id)) continue;
    const uses = el('div', 'pb-uses');
    uses.style.setProperty('--c', bot.colour);
    for (const use of bot.uses) {
      const u = el('button', 'pb-use' + (bot === current && use === currentUse ? ' on' : ''), use.title);
      u.type = 'button';
      u.setAttribute('data-bot-say', `${use.title}: ${use.scene}`);
      u.addEventListener('click', () => choose(bot, use, false));
      uses.append(u);
    }
    list.append(uses);
  }
  const footer = el('div', 'pb-list-foot', 'One bot per job, each with its own chats, Linux user and files.');
  list.append(footer);
}

function drawPanel() {
  panel.style.setProperty('--c', current.colour);
  panel.replaceChildren();
  const head = el('div', 'pb-panel-head');
  const title = el('div');
  title.append(el('div', 'pb-panel-bot', current.name), el('h3', null, currentUse.title));
  head.append(avatar(current, 56), title);
  const scene = el('p', 'pb-scene', currentUse.scene);
  const youSay = el('div', 'pb-say');
  youSay.append(el('span', 'pb-label', 'You say'), el('p', null, currentUse.say));
  youSay.setAttribute('data-bot-say', 'You just tell it, in plain words. Like a chat.');
  const does = el('div', 'pb-does');
  does.append(el('span', 'pb-label', `${current.name} does`));
  const steps = el('ol');
  for (const s of currentUse.does) steps.append(el('li', null, s));
  does.append(steps);
  does.setAttribute('data-bot-say', 'You watch it happen on its own desktop, and you can take over any time.');
  const note = el('p', 'pb-note', current.isNew
    ? 'Example ideas. Your bot follows your instructions, with PersonaBot\'s safety rules on top.'
    : `Example uses. ${current.name} works on its own Linux desktop as the user "${current.user}", and asks before anything important.`);
  panel.append(head, scene, youSay, does, note);
  panel.setAttribute('aria-label', `${current.name}: ${currentUse.title}`);
}

function choose(bot, use, fromBot) {
  log('choose', bot.id, use?.id);
  if (fromBot && bot === current && use === null) open.delete(bot.id);
  else { open = new Set([bot.id]); current = bot; currentUse = use ?? bot.uses[0]; }
  drawButton(); drawList(); drawPanel();
  history.replaceState(null, '', `#bots/${current.id}/${currentUse.id}`);
  // On a phone, choosing a use closes the dropdown and shows the panel.
  if (!fromBot && matchMedia('(max-width: 760px)').matches) { selector.classList.remove('open'); button.setAttribute('aria-expanded', 'false'); panel.scrollIntoView({ behavior: 'smooth', block: 'nearest' }); }
}

button.addEventListener('click', () => {
  const nowOpen = !selector.classList.contains('open');
  selector.classList.toggle('open', nowOpen);
  button.setAttribute('aria-expanded', String(nowOpen));
});

// #bots/<bot>/<use> opens on that one.
const [, botId, useId] = (location.hash.match(/^#bots\/([\w-]+)(?:\/([\w-]+))?/) || []);
const fromLink = BOTS.find(b => b.id === botId);
if (fromLink) { current = fromLink; currentUse = fromLink.uses.find(u => u.id === useId) ?? fromLink.uses[0]; open = new Set([fromLink.id]); }
drawButton(); drawList(); drawPanel();
// The list starts open beside the panel on wide screens (a side menu); folded into the button on phones.
// A #bots/<bot>/<use> link followed on this page opens that one too.
addEventListener('hashchange', () => {
  const [, id, use] = (location.hash.match(/^#bots\/([\w-]+)(?:\/([\w-]+))?/) || []);
  const bot = BOTS.find(b => b.id === id);
  if (!bot) return;
  log('hashchange', id, use);
  choose(bot, bot.uses.find(u => u.id === use) ?? bot.uses[0], false);
  root.scrollIntoView({ behavior: 'smooth' });
});
// It follows the window: widen past a phone and it opens; narrow to one and it folds.
const narrow = matchMedia('(max-width: 760px)');
const fit = () => { selector.classList.toggle('open', !narrow.matches); button.setAttribute('aria-expanded', String(!narrow.matches)); log('fit', narrow.matches ? 'narrow' : 'wide'); };
narrow.addEventListener('change', fit);
fit();
if (fromLink) root.scrollIntoView();
log('ready', current.id, currentUse.id);
