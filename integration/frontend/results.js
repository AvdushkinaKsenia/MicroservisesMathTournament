const selector = document.querySelector('#tournament-select');
const footer = document.querySelector('#main .footer');
const section = document.createElement('section');
section.className = "scoreboard-results";
section.hidden = true;
section.setAttribute('aria-label', 'Баллы и результаты');
footer.before(section);

const live = document.createElement('div');
const official = document.createElement('div');
section.append(live, official);
let selected = '';
let cleanup = () => {};

const taskStatuses = {
    NotSubmitted: 'Не сдано',
    Correct: 'Верно',
    Incorrect: 'Неверно',
    AppealUpheld: 'Апелляция удовлетворена',
    AppealRejected: 'Апелляция отклонена'
};

function taskResult(result) {
    if (!result) return null;
    const mark = document.createElement('span');
    mark.className = 'scoreboard-task';
    mark.dataset.scoreStatus = result.status;
    mark.textContent = result.points + ' · ' + (taskStatuses[result.status] ?? result.status);
    return mark;
}

function heading(parent, label) {
    const node = document.createElement('h2');
    node.textContent = label;
    parent.replaceChildren(node);
}

function paragraph(parent, label) {
    const node = document.createElement('p');
    node.textContent = label;
    parent.append(node);
}

function table(parent, title, labels, rows) {
    const node = document.createElement('table');
    const caption = node.createCaption();
    caption.textContent = title;
    const columns = node.createTHead().insertRow();
    for (const label of labels) {
        const th = document.createElement('th');
        th.scope = 'col';
        th.textContent = label;
        columns.append(th);
    }
    const body = node.createTBody();
    for (const values of rows) {
        const tr = body.insertRow();
        for (const value of values) {
            const cell = tr.insertCell();
            if (value instanceof HTMLElement) cell.append(value);
            else cell.textContent = value ?? '—';
        }
    }
    const wrapper = document.createElement('div');
    wrapper.className = 'scoreboard-table';
    wrapper.append(node);
    parent.append(wrapper);
}

async function json(url, signal) {
    const response = await fetch(url, { signal, credentials: 'omit' });
    if (response.status === 404 || response.status === 409) return null;
    if (!response.ok) throw new Error('Public API unavailable');
    return await response.json();
}

function selectTournament() {
    if (selector.value === selected) return;
    cleanup();
    selected = selector.value;
    section.hidden = !selected;
    if (!selected) return;

    const id = encodeURIComponent(selected);
    const scores = '/scores-api/tournaments/' + id;
    const results = '/results-api/api/tournaments/' + id;
    const abort = new AbortController();
    let stream;
    let retry;
    let refresh;
    let latest = -1;
    let gameIds = [];
    let names = new Map();

    function draw(snapshot) {
        if (abort.signal.aborted || snapshot.version < latest) return;
        latest = snapshot.version;
        names = new Map(snapshot.teams.map(team => [team.id, team.name]));
        gameIds = snapshot.games.filter(game => game.status === 'Finalized' || game.status === 'Scored')
            .map(game => game.gameId);
        heading(live, 'Онлайн-таблица');
        if (snapshot.games.every(game => game.status === 'Configured')) paragraph(live, 'Игры ещё не начались.');
        for (const game of snapshot.games) {
            if (game.status === 'Configured') continue;
            const labels = ['Команда', ...game.taskIds.map(task => 'Задача ' + task), 'Баллы', 'Место', 'Очки'];
            const rows = game.rows.map(row => {
                const tasks = new Map(row.tasks.map(task => [task.taskId, task]));
                return [names.get(row.teamId) ?? row.teamId, ...game.taskIds.map(id => taskResult(tasks.get(id))),
                    row.score, row.place, row.points];
            });
            table(live, game.gameId, labels, rows);
        }
    }

    async function updateOfficial() {
        try {
            const standings = await json(results + '/standings', abort.signal);
            const games = await Promise.all(gameIds.map(async game => [
                game, await json(results + '/games/' + encodeURIComponent(game) + '/results', abort.signal)
            ]));
            if (abort.signal.aborted) return;
            heading(official, 'Официальные результаты');
            if (standings?.standings.length) {
                table(official, 'Турнирный зачёт', ['Место', 'Команда', 'Очки', 'Победитель'],
                    standings.standings.map(row => [row.place, names.get(row.teamId) ?? row.teamId,
                        row.totalPoints, standings.status === 'Completed' && row.isWinner ? 'Да' : '']));
            } else {
                paragraph(official, 'Официальный зачёт ещё формируется.');
            }
            for (const [game, value] of games) {
                if (value) table(official, game, ['Место', 'Команда', 'Баллы', 'Очки'],
                    value.results.map(row => [row.place, names.get(row.teamId) ?? row.teamId, row.score, row.points]));
            }
        } catch {
            if (!abort.signal.aborted) {
                heading(official, 'Официальные результаты');
                paragraph(official, 'Сервис результатов временно недоступен.');
            }
        } finally {
            if (!abort.signal.aborted) refresh = setTimeout(updateOfficial, 4000);
        }
    }

    async function connect() {
        try {
            const current = await json(scores + '/scoreboard', abort.signal);
            if (abort.signal.aborted) return;
            if (!current) {
                retry = setTimeout(connect, 4000);
                return;
            }
            draw(current);
            stream = new EventSource(scores + '/scoreboard/stream');
            stream.onmessage = event => draw(JSON.parse(event.data));
            stream.onerror = () => {
                if (stream.readyState === EventSource.CLOSED && !abort.signal.aborted) {
                    retry = setTimeout(connect, 4000);
                }
            };
        } catch {
            if (!abort.signal.aborted) retry = setTimeout(connect, 4000);
        }
    }

    heading(live, 'Онлайн-таблица');
    paragraph(live, 'Ожидаем данные от Scores.');
    heading(official, 'Официальные результаты');
    void connect();
    void updateOfficial();
    cleanup = () => {
        abort.abort();
        stream?.close();
        clearTimeout(retry);
        clearTimeout(refresh);
    };
}
selector.addEventListener('change', selectTournament);
// Tournament populates the picker asynchronously and can restore its selection.
new MutationObserver(selectTournament).observe(selector, { childList: true });
window.addEventListener('pagehide', () => cleanup());
selectTournament();
