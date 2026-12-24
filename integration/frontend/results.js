const selector = document.querySelector('#tournament-select');
const footer = document.querySelector('#main .footer');
const section = document.createElement('section');
section.className = "scoreboard-results";
section.hidden = true;
section.setAttribute('aria-label', 'Баллы и результаты');
footer.before(section);

const connection = document.createElement('p');
connection.className = 'scoreboard-connection';
connection.setAttribute('role', 'status');
const live = document.createElement('div');
const official = document.createElement('div');
section.append(connection, live, official);
let selected = '';
let pageActive = true;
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
    const response = await fetch(url, {
        signal: AbortSignal.any([signal, AbortSignal.timeout(8000)]),
        credentials: 'omit',
        cache: 'no-store'
    });
    if (response.status === 404 || response.status === 409) return null;
    if (!response.ok) throw new Error('Public API unavailable');
    return await response.json();
}

const connectionLabels = {
    completed: 'Турнир завершён',
    live: 'Прямой эфир',
    polling: 'Периодическое обновление',
    unavailable: 'Данные временно недоступны'
};

function backoff(base, maximum, failures) {
    const ceiling = Math.min(maximum, base * 2 ** Math.min(failures, 6));
    return ceiling * (0.65 + Math.random() * 0.35);
}

function selectTournament() {
    if (!pageActive || selector.value === selected) return;
    cleanup();
    selected = selector.value;
    section.hidden = !selected;
    if (!selected) return;

    const id = encodeURIComponent(selected);
    const scores = '/scores-api/tournaments/' + id;
    const results = '/results-api/api/tournaments/' + id;
    const session = new AbortController();
    const signal = session.signal;
    let latest = -1;
    let names = new Map();

    let stream;
    let streamReady = false;
    let finished = false;
    let streamTimer;
    let streamFailures = 0;
    let pollTimer;
    let pollRequest;
    let pollFailures = 0;
    let pollHealthy = false;

    let board;
    let tournament;
    let scoresUnavailable = true;
    let standings;
    let standingsKey;
    const gameResults = new Map();
    let officialTimer;
    let officialLoading = false;
    let officialFailures = 0;

    const review = document.createElement('details');
    const summary = document.createElement('summary');
    summary.textContent = 'Разбор заданий';
    const panel = document.createElement('div');
    review.append(summary, panel);
    section.append(review);
    let reviewTimer, redrawReview, loadingReview = false;
    const published = new Map();

    function choose(title, values) {
        const label = document.createElement('label');
        label.append(title + ' ');
        const select = document.createElement('select');
        select.setAttribute('aria-label', title);
        for (const [value, name] of values) select.add(new Option(name, value));
        label.append(select);
        panel.append(label);
        return select;
    }

    async function openReview() {
        clearTimeout(reviewTimer);
        if (!review.open || loadingReview || signal.aborted) return;
        loadingReview = true;
        redrawReview = null;
        panel.replaceChildren();
        const retry = document.createElement('button');
        retry.className = 'button secondary';
        retry.textContent = 'Обновить разбор';
        retry.onclick = openReview;
        try {
            const response = await fetch('/tournaments/' + id, { credentials: 'omit', cache: 'no-store',
                signal: AbortSignal.any([signal, AbortSignal.timeout(8000)]) });
            if (!response.ok) throw new Error();
            const info = await response.json();
            if (signal.aborted || !review.open) return;
            const server = Date.parse(response.headers.get('Date'));
            const baseline = performance.now();
            const games = info.games.filter(g => g.solutionsClosed);
            if (!games.length) {
                paragraph(panel, 'Эталоны появятся после закрытия приёма решений.');
                panel.append(retry);
                return;
            }
            const game = choose('Игра', games.map(g => [g.id, g.type + ' · ' + g.id]));
            game.value = games.at(-1).id;
            const team = choose('Команда', info.teams.map(t => [t.id, t.name]));
            const errors = document.createElement('input');
            errors.type = 'checkbox';
            const filter = document.createElement('label');
            filter.append(errors, ' Только ошибки');
            const deadline = document.createElement('p');
            const output = document.createElement('div');
            panel.append(filter, retry, deadline, output);
            const tick = () => {
                clearTimeout(reviewTimer);
                if (!review.open || signal.aborted) return;
                const current = games.find(g => g.id === game.value);
                const left = Math.ceil((Date.parse(current.appealsDue) - server - performance.now() + baseline) / 1000);
                deadline.textContent = current.appealsClosed || left <= 0 ? 'Срок апелляций истёк.' :
                    Number.isFinite(left) ? 'На апелляции осталось ' + Math.floor(left / 60) + ' мин ' + left % 60 + ' с' :
                    'Апелляции до ' + new Date(current.appealsDue).toLocaleString();
                if (left > 0 && !current.appealsClosed) reviewTimer = setTimeout(tick, 1000);
            };
            let sequence = 0;
            const drawReview = async () => {
                if (!review.open || signal.aborted) return;
                const request = ++sequence;
                const key = game.value;
                output.replaceChildren();
                if (!published.has(key)) {
                    const path = '/tournaments/' + id + '/games/' + encodeURIComponent(key) + '/answers';
                    published.set(key, fetch(path, { credentials: 'omit',
                        signal: AbortSignal.any([signal, AbortSignal.timeout(8000)]) }).then(r => {
                        if (!r.ok) throw new Error();
                        return r.json();
                    }).catch(() => { published.delete(key); return null; }));
                }
                const answers = await published.get(key);
                if (signal.aborted || !review.open || request !== sequence || !output.isConnected) return;
                if (!answers) return paragraph(output, 'Не удалось получить эталоны. Обновите разбор.');
                const rows = scoresUnavailable ? null : board?.games.find(g => g.gameId === key)?.rows;
                const current = rows?.find(r => r.teamId === team.value);
                errors.disabled = !current;
                if (!current) paragraph(output, 'Результаты команды пока недоступны. Показаны все эталоны.');
                const items = [];
                for (const answer of answers) {
                    const task = current?.tasks.find(t => t.taskId === answer.id);
                    if (current && errors.checked && !['Incorrect','AppealRejected'].includes(task?.status)) continue;
                    const detail = document.createElement('details');
                    const title = document.createElement('summary');
                    title.textContent = answer.id;
                    detail.append(title);
                    paragraph(detail, answer.statement);
                    items.push([detail, answer.reference, taskStatuses[task?.status], task?.points]);
                }
                if (items.length) table(output, 'Ответы команды', ['Задание', 'Эталон', 'Результат', 'Баллы'], items);
                else paragraph(output, 'Ошибочных решений нет.');
                if (!rows?.length) return;
                const totals = new Map(answers.map(a => [a.id, [0,0,0,0]]));
                for (const row of rows) for (const task of row.tasks) {
                    const counts = totals.get(task.taskId);
                    if (!counts || task.status === 'NotSubmitted') continue;
                    counts[0]++;
                    if (['Correct','AppealUpheld'].includes(task.status)) counts[1]++;
                    if (task.status === 'AppealUpheld') counts[2]++;
                    if (task.status === 'AppealRejected') counts[3]++;
                }
                table(output, 'Статистика игры', ['Задание','Сдано','Верно','Неверно','Не сдано','Успех среди сданных','Апелляции приняты','Отклонены'],
                    [...totals].map(([task, [sent, ok, yes, no]]) =>
                        [task, sent, ok, sent-ok, rows.length-sent, sent ? Math.round(ok*100/sent)+'%' : '—', yes, no]));
            };
            redrawReview = drawReview;
            game.onchange = () => { tick(); drawReview(); };
            team.onchange = errors.onchange = drawReview;
            tick();
            void drawReview();
        } catch {
            if (!signal.aborted) {
                paragraph(panel, 'Tournament временно недоступен.');
                panel.append(retry);
            }
        } finally { loadingReview = false; }
    }
    review.ontoggle = openReview;

    function setMode(mode) {
        const previouslyUnavailable = scoresUnavailable;
        scoresUnavailable = mode === 'unavailable';
        if (!previouslyUnavailable && scoresUnavailable) refreshOfficial();
        if (scoresUnavailable !== previouslyUnavailable) redrawReview?.();
        if (connection.dataset.mode === mode) return;
        connection.dataset.mode = mode;
        connection.textContent = connectionLabels[mode];
    }

    function draw(snapshot) {
        if (signal.aborted || snapshot.version <= latest) return;
        latest = snapshot.version;
        board = snapshot;
        names = new Map(snapshot.teams.map(team => [team.id, team.name]));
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

        redrawReview?.();
        refreshOfficialAfterChange();
        finishIfReady();
    }

    function officialState() {
        const scoresGames = board?.games ?? [];
        const tournamentGames = tournament?.games ?? [];
        const completed = standings?.status === 'Completed';
        const confirmed = new Set(gameResults.keys());
        const eligible = new Set(confirmed);
        const all = new Set();

        for (const game of scoresGames) {
            all.add(game.gameId);
            if (game.status === 'Finalized') confirmed.add(game.gameId);
            if (game.status === 'Scored' || game.status === 'Finalized') eligible.add(game.gameId);
        }

        for (const game of tournamentGames) {
            all.add(game.id);
            if (game.status === 'Completed') confirmed.add(game.id);
            if (game.status === 'Completed' || (scoresUnavailable && game.status === 'Running')) eligible.add(game.id);
        }

        const complete = board?.complete === true || tournament?.status === 'Completed';
        return {
            key: JSON.stringify([[...confirmed].sort(), complete]),
            complete,
            games: [...(completed ? all : eligible)],
            queryTournament: scoresUnavailable && (!tournament || !completed)
        };
    }

    let officialTarget;
    function refreshOfficialAfterChange() {
        const { key, games } = officialState();
        const target = JSON.stringify([key, games]);
        if (target === officialTarget) return;
        officialTarget = target;
        officialFailures = 0;
        refreshOfficial();
    }

    function drawOfficial(unavailable = false) {
        heading(official, 'Официальные результаты');
        if (standings?.standings.length) {
            table(official, 'Турнирный зачёт', ['Место', 'Команда', 'Очки', 'Победитель'],
                standings.standings.map(row => [row.place, names.get(row.teamId) ?? row.teamId,
                    row.totalPoints, standings.status === 'Completed' && row.isWinner ? 'Да' : '']));
        } else if (!unavailable) {
            paragraph(official, 'Официальный зачёт ещё формируется.');
        }
        for (const game of officialState().games) {
            const value = gameResults.get(game);
            if (!value) continue;
            table(official, game, ['Место', 'Команда', 'Баллы', 'Очки'],
                value.results.map(row => [row.place, names.get(row.teamId) ?? row.teamId, row.score, row.points]));
        }
        if (unavailable) paragraph(official, 'Сервис результатов временно недоступен.');
    }

    function refreshOfficial() {
        clearTimeout(officialTimer);
        if (signal.aborted || finished || officialLoading) return;

        const requested = officialState();
        const missing = requested.games.filter(game => !gameResults.has(game));
        const loadStandings = standings?.status !== 'Completed' &&
            (standingsKey !== requested.key || requested.queryTournament);
        if (!loadStandings && !missing.length && !requested.queryTournament) return;

        officialLoading = true;
        void loadOfficial(requested, loadStandings, missing);
    }

    async function loadOfficial(requested, loadStandings, missing) {
        const [summary, metadata, ...games] = await Promise.allSettled([
            loadStandings ? json(results + '/standings', signal) : standings,
            requested.queryTournament ? json('/tournaments/' + id, signal) : tournament,
            ...missing.map(game => json(results + '/games/' + encodeURIComponent(game) + '/results', signal))
        ]);
        officialLoading = false;
        if (signal.aborted) return;

        if (loadStandings && summary.status === 'fulfilled') {
            if (summary.value) standings = summary.value;
            if (!requested.complete || summary.value?.status === 'Completed') standingsKey = requested.key;
        }
        if (metadata.status === 'fulfilled' && metadata.value) {
            tournament = metadata.value;
            if (!board) names = new Map(tournament.teams.map(team => [team.id, team.name]));
        }
        games.forEach((result, index) => {
            if (result.status === 'fulfilled' && result.value) gameResults.set(missing[index], result.value);
        });
        drawOfficial(summary.status === 'rejected' || games.some(result => result.status === 'rejected'));

        finishIfReady();
        if (finished) return;
        const current = officialState();
        const newGames = current.games.some(game => !requested.games.includes(game));
        if (newGames || (current.key !== requested.key && standings?.status !== 'Completed')) {
            refreshOfficial();
        } else if ((standings?.status !== 'Completed' && standingsKey !== current.key) ||
                   current.games.some(game => !gameResults.has(game)) || current.queryTournament) {
            officialTimer = setTimeout(refreshOfficial, backoff(4000, 30000, officialFailures++));
        } else {
            officialFailures = 0;
        }
    }

    function finishIfReady() {
        if (finished || !board?.complete || standings?.status !== 'Completed' ||
            !board.games.length || !officialState().games.every(id => gameResults.has(id))) return;
        finished = true;
        clearTimeout(officialTimer);
        clearTimeout(streamTimer);
        stopPolling();
        const active = stream;
        stream = undefined;
        active?.close();
        setMode('completed');
    }

    function schedulePoll() {
        if (signal.aborted || finished || streamReady || pollRequest || pollTimer !== undefined) return;
        pollTimer = setTimeout(() => {
            pollTimer = undefined;
            void poll();
        }, backoff(5000, 20000, pollFailures));
    }

    async function poll() {
        if (signal.aborted || finished || streamReady || pollRequest) return;
        const controller = new AbortController();
        pollRequest = controller;
        try {
            const snapshot = await json(scores + '/scoreboard', controller.signal);
            if (signal.aborted || controller.signal.aborted || streamReady) return;
            if (!snapshot) throw new Error('Public scoreboard unavailable');
            pollFailures = 0;
            pollHealthy = true;
            setMode('polling');
            draw(snapshot);
        } catch {
            if (!signal.aborted && !controller.signal.aborted && !streamReady) {
                pollFailures++;
                pollHealthy = false;
                setMode('unavailable');
            }
        } finally {
            pollRequest = undefined;
            schedulePoll();
        }
    }

    function stopPolling() {
        clearTimeout(pollTimer);
        pollTimer = undefined;
        pollRequest?.abort();
    }

    function connect() {
        if (signal.aborted || finished || stream) return;
        const source = new EventSource(scores + '/scoreboard/stream');
        stream = source;

        function disconnect() {
            if (signal.aborted || stream !== source) return;
            source.close();
            stream = undefined;
            const wasLive = streamReady;
            streamReady = false;
            clearTimeout(streamTimer);
            setMode(wasLive || pollHealthy ? 'polling' : 'unavailable');
            schedulePoll();
            streamTimer = setTimeout(connect, backoff(5000, 20000, streamFailures++));
        }

        // Own the retry schedule. EventSource errors do not expose an HTTP status.
        source.onerror = disconnect;
        streamTimer = setTimeout(disconnect, 10000);
        source.onmessage = event => {
            if (signal.aborted || stream !== source) return;
            let snapshot;
            try {
                snapshot = JSON.parse(event.data);
            } catch {
                disconnect();
                return;
            }
            const recovered = !streamReady;
            streamReady = true;
            streamFailures = 0;
            clearTimeout(streamTimer);
            stopPolling();
            setMode('live');
            draw(snapshot);
            if (recovered && officialFailures) refreshOfficial();
        };
    }

    heading(live, 'Онлайн-таблица');
    paragraph(live, 'Ожидаем данные от Scores.');
    heading(official, 'Официальные результаты');
    setMode('unavailable');
    refreshOfficial();
    connect();
    void poll();
    cleanup = () => {
        session.abort();
        clearTimeout(reviewTimer);
        review.remove();
        stream?.close();
        stopPolling();
        clearTimeout(streamTimer);
        clearTimeout(officialTimer);
    };
}
selector.addEventListener('change', selectTournament);
// Tournament populates the picker asynchronously and can restore its selection.
new MutationObserver(selectTournament).observe(selector, { childList: true });
window.addEventListener('pagehide', () => {
    pageActive = false;
    cleanup();
    selected = '';
    section.hidden = true;
});
window.addEventListener('pageshow', () => {
    pageActive = true;
    selectTournament();
});
selectTournament();
