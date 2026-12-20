export function escapeHtml(value) {
    return String(value ?? '').replace(/[&<>"']/g, character => ({
        '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
    })[character]);
}

export const icon = name => `<svg aria-hidden="true"><use href="#i-${name}"/></svg>`;

const labels = {
    Draft: 'Черновик', Registration: 'Регистрация открыта', Running: 'Турнир идёт',
    Configured: 'Ожидает старта', Preparing: 'Подготовка игры',
    Compensating: 'Освобождаем резервы', Completed: 'Турнир завершён'
};

const dateFormat = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'long', timeStyle: 'short' });
const formatDate = value => value ? dateFormat.format(new Date(value)) : '—';
const gameConfig = game => game.config ?? game;
const gameStatus = game => ['Preparing', 'Compensating'].includes(game.preparationStatus)
    ? game.preparationStatus : game.status;
const preparationFailures = {
    incompatible_game_scoring: 'Настройки баллов выходят за допустимые диапазоны Scores.',
    preparation_timeout: 'Истёк срок подготовки игры.',
    scoreboard_preparation_rejected: 'Scores отклонил резервирование таблицы.',
    forms_preparation_rejected: 'Поставщик отклонил резервирование бланков.'
};

function badge(status, game = false) {
    const known = Object.hasOwn(labels, status);
    const gameLabels = { Running: 'Игра идёт', Completed: 'Игра завершена' };
    const label = game && Object.hasOwn(gameLabels, status) ? gameLabels[status] : known ? labels[status] : status;
    return `<span class="badge ${known ? status.toLowerCase() : ''}">${escapeHtml(label)}</span>`;
}

function button(text, action, glyph, style = 'primary', attributes = '') {
    return `<button type="button" class="button ${style}" data-action="${action}" ${attributes}>
        ${glyph ? icon(glyph) : ''}${text}
    </button>`;
}

export function overview(tournament, editable, captain) {
    const { teams, games, status } = tournament;
    let action = '';
    if (editable && status === 'Draft') {
        const ready = games.length > 0 && tournament.regulation.trim();
        action = button('Открыть регистрацию', 'publish', 'check', 'primary',
            ready ? '' : 'disabled aria-describedby="publish-hint"');
        if (!ready) action += '<p id="publish-hint" class="action-hint">Добавьте игру и заполните регламент.</p>';
    }
    if (editable && status === 'Registration') {
        const ready = teams.length >= 2 && games.length > 0;
        action = button('Начать турнир', 'start', 'play', 'primary',
            ready ? '' : 'disabled aria-describedby="start-hint"');
        if (!ready) action += '<p id="start-hint" class="action-hint">Нужны минимум две команды и одна игра.</p>';
    }
    if (captain && status === 'Registration')
        action = button('Зарегистрировать команду', 'register', 'plus');

    return `<section class="hero">
        <div class="hero-copy">
            <h2>${escapeHtml(tournament.name)}</h2>
            <div class="hero-meta"><span>${icon('clock')}${escapeHtml(formatDate(tournament.starts))}</span>${badge(status)}</div>
            ${action ? `<div class="hero-actions">${action}</div>` : ''}
        </div>
        <div class="hero-art" aria-hidden="true">
            <div class="orbit"></div><span class="sigma">∑</span><span class="formula">a² + b² = c²</span><span class="pi">π</span>
        </div>
    </section>
    <div class="metric-grid">
        ${metric('Команды', teams.length, `${teams.length * 4} участников`, 'users')}
        ${metric('Игры', games.length, '', 'game')}
        ${metric('Окончание турнира', formatDate(tournament.ends), '', 'clock', 'metric-date')}
    </div>
    <div class="columns">
        <section class="panel">
            <div class="panel-head"><h2>${icon('game')}Программа турнира</h2>
                <button type="button" class="text-button" data-view="games">Все игры</button>
            </div>
            <div class="panel-body">${games.map((game, index) => `<div class="mini-game">
                <span class="game-num">${index + 1}</span><div><strong>${escapeHtml(gameConfig(game).type)}</strong>
                    <p>${escapeHtml(gameConfig(game).id)}</p>${badge(gameStatus(game), true)}</div>
            </div>`).join('') || '<p class="form-note">Игры пока не настроены.</p>'}</div>
        </section>
        <section class="panel regulation">
            <div class="panel-head"><h2>Регламент</h2>${editable ? button('Изменить', 'settings', 'edit', 'secondary small-button') : ''}</div>
            <div class="panel-body">
                <p class="regulation-text">${escapeHtml(tournament.regulation || 'Регламент ещё не заполнен.')}</p>
                <div class="rule-line"><span>Размер команды</span><strong>4 участника</strong></div>
                ${tournament.jury ? `<div class="rule-line"><span>Старший жюри</span><strong>${escapeHtml(tournament.senior)}</strong></div>` : ''}
            </div>
        </section>
    </div>`;
}

function metric(title, value, note, glyph, valueClass = '') {
    return `<div class="metric">
        <div class="metric-icon">${icon(glyph)}</div><div class="metric-label">${title}</div>
        <div class="metric-value ${valueClass}">${escapeHtml(value)}</div>
        ${note ? `<div class="metric-note">${escapeHtml(note)}</div>` : ''}
    </div>`;
}

export function teamsView(tournament, captain) {
    const { teams, status } = tournament;
    const action = captain && status === 'Registration'
        ? button('Зарегистрировать команду', 'register', 'plus', 'primary small-button') : badge(status);
    return `<section class="panel"><div class="panel-head"><div>
        <h2>${icon('users')}Команды турнира</h2><p>Зарегистрировано: ${teams.length}</p>
    </div>${action}</div></section>
    ${teams.length ? `<div class="team-grid">${teams.map((team, i) => teamCard(team, i, status === 'Registration' && !!team.members)).join('')}</div>` : `
        <section class="panel"><div class="empty">${icon('users')}<h3>Команд пока нет</h3></div></section>`}`;
}

function teamCard(team, index, editable) {
    const initials = team.name.trim().split(/\s+/).slice(0, 2).map(word => word[0]).join('').toUpperCase();
    const members = team.members?.map(member => `<div class="member">
        <span class="member-mark">${escapeHtml(member[0]?.toUpperCase())}</span>${escapeHtml(member)}
        ${member === team.captain ? '<small>Капитан</small>' : ''}
    </div>`).join('') ?? '';
    return `<article class="team-card">
        <span class="team-emblem tone-${index % 4}">${escapeHtml(initials)}</span><h3>${escapeHtml(team.name)}</h3>
        <p>4 участника · ${escapeHtml(team.id)}</p>${members}
        ${editable ? `<button type="button" class="button secondary" data-action="edit-team" data-team="${index}">Изменить команду</button>` : ''}
    </article>`;
}

export function gamesView(tournament, editable, owner) {
    const next = tournament.games.find(game => game.status !== 'Completed');
    const add = editable ? button('Добавить игру', 'add-game', 'plus', 'primary small-button',
        tournament.games.length >= 32 ? 'disabled title="Достигнут лимит игр"' : '') : '';
    return `<section class="panel"><div class="panel-head">
        <h2>${icon('game')}Программа турнира</h2>${add}
    </div></section>${tournament.games.map((game, index) => {
        const config = gameConfig(game);
        const gameAttribute = `data-game-id="${escapeHtml(config.id)}"`;
        const canStart = owner && tournament.status === 'Running' && game === next && game.status === 'Configured' &&
            (!game.preparationStatus || game.preparationStatus === 'Compensated');
        const launch = canStart ? button(game.preparationStatus ? 'Повторить запуск' : 'Начать игру',
            'start-game', 'play', 'primary small-button', gameAttribute) : '';
        const controls = editable ? button('Изменить', 'edit-game', 'edit', 'secondary small-button', gameAttribute) +
            button('Удалить', 'delete-game', null, 'danger small-button', gameAttribute) : '';
        return `<article class="game-card"><span class="game-num">${index + 1}</span>
            <div><h3>${escapeHtml(config.type)}</h3><p>${escapeHtml(config.id)}</p>
                ${config.tasks ? `<div class="game-tags">
                    <span>${icon('grid')}Задач: ${config.tasks.length}</span>
                    <span>${icon('clock')}Решения: ${config.solutionSeconds} с</span>
                    <span>На апелляции после сдачи: ${config.appealSeconds - config.solutionSeconds} с</span>
                </div>` : ''}
                ${game.preparationFailure ? `<p>${escapeHtml(preparationFailures[game.preparationFailure] ?? 'Подготовка не удалась.')}</p>` : ''}
                ${game.preparationStatus === 'Compensated' ? '<p>Оба резерва освобождены.</p>' : ''}
                ${game.solutionsDue ? `<p>${game.solutionsClosed ? 'Приём решений закрыт.' : `Решения до ${escapeHtml(formatDate(game.solutionsDue))}.`}
                    ${game.appealsClosed ? 'Приём апелляций закрыт.' : `Апелляции до ${escapeHtml(formatDate(game.appealsDue))}.`}</p>` : ''}
            </div><div class="game-actions">${badge(gameStatus(game), true)}${controls}${launch}</div>
        </article>`;
    }).join('') || `<section class="panel"><div class="empty">${icon('game')}
        <h3>Игры пока не настроены</h3>
    </div></section>`}`;
}