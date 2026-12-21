import { escapeHtml, gamesView, icon, overview, teamsView } from './ui.js';
import { enableGameFields, gameFields, input, readGame, readRegistration, readSettings,
    registrationFields, settingsFields } from './forms.js';

const $ = selector => document.querySelector(selector);
const dialog = $('#modal');
const form = $('#modal-form');
const modalBody = $('#modal-body');
const submit = $('#modal-submit');
const selector = $('#tournament-select');

const views = {
    overview: ['Обзор турнира', 'Регламент и состояние турнира.'],
    teams: ['Команды', 'Участники и регистрация.'],
    games: ['Игры', 'Порядок игр, задачи и сроки.']
};
const labels = {
    revision_conflict: 'Турнир изменился. Закройте форму, обновите данные и повторите действие.',
    idempotency_key_reused: 'Ключ уже использован для другой команды. Закройте форму и повторите действие.',
    organizer_required: 'Изменять турнир может только его организатор.',
    not_published: 'Этот турнир пока закрыт для просмотра.',
    registration_closed: 'Регистрация сейчас закрыта.',
    tournament_already_started: 'После старта редактирование закрыто.',
    captain_required: 'Команду может зарегистрировать её капитан.',
    exactly_four_distinct_members: 'Укажите четырёх разных участников, включая капитана.',
    team_or_member_already_registered: 'Команда или один из участников уже зарегистрированы.',
    team_name_taken: 'Такое название уже занято.',
    team_limit_reached: 'Достигнут лимит команд.',
    game_limit_reached: 'Достигнут лимит игр.',
    not_ready_to_publish: 'Для публикации добавьте игру и заполните регламент.',
    two_teams_and_games_required: 'Для старта нужны минимум две команды и одна игра.',
    registration_must_be_open: 'Сначала откройте регистрацию.',
    invalid_tournament: 'Проверьте даты, название и состав жюри. Старший жюри должен быть в списке.',
    incompatible_game_scoring: 'Стоимость ответов или множитель выходят за допустимые диапазоны Scores.',
    incompatible_projection_name: 'Проверьте названия турнира и команд: управляющие символы не допускаются.',
    invalid_game: 'Проверьте задачи, множители и сроки. Срок апелляций должен быть не меньше срока решений.',
    invalid_page: 'Не удалось прочитать список турниров.',
    tournament_exists: 'Турнир с таким идентификатором уже существует.',
    tournament_not_found: 'Турнир не найден.',
    game_not_found: 'Игра уже удалена.',
    game_preparation_peers_required: 'Для запуска игры подключите Scores и поставщика бланков.',
    game_preparation_in_progress: 'Игра уже готовится или ожидает освобождения резервов.',
    tournament_not_running: 'Сначала начните турнир.',
    previous_game_not_completed_or_wrong_order: 'Сначала завершите предыдущую игру.'
};
const statusMessages = {
    401: 'Проверьте токен доступа.',
    403: 'У этой учётной записи нет доступа к действию.',
    413: 'Размер запроса превышает лимит. Для настройки игры доступно 2 МиБ, для остальных запросов — 128 КиБ.',
    429: 'Слишком много запросов. Попробуйте чуть позже.'
};

const state = {
    account: null,
    selection: new URLSearchParams(location.search).get('tournament'),
    entries: [],
    tournament: null,
    loading: true,
    error: ''
};

let loadController;
let modalAction;
let submitting = false;
let toastTimer;
let progressTimer;

const organizer = () => state.account?.role === 'Organizer';
const captain = () => state.account?.role === 'Captain';
const owner = () => organizer() && state.tournament?.organizer === state.account.id;
const editable = () => owner() &&
    ['Draft', 'Registration'].includes(state.tournament.status);
const tournamentPath = id => `/tournaments/${encodeURIComponent(id)}`;

async function request(path, { method = 'GET', body, token = state.account?.token, revision, key, signal } = {}) {
    const headers = { Accept: 'application/json' };
    if (token) headers.Authorization = `Bearer ${token}`;
    if (revision !== undefined) headers['If-Match'] = `"${revision}"`;
    if (key) headers['Idempotency-Key'] = key;
    if (body !== undefined) headers['Content-Type'] = 'application/json';

    let response;
    try {
        response = await fetch(path, {
            method, headers, signal, cache: 'no-store', mode: 'same-origin', redirect: 'error',
            body: body === undefined ? undefined : JSON.stringify(body)
        });
    } catch (error) {
        if (error.name === 'AbortError') throw error;
        throw new Error('Нет связи с Tournament. Проверьте запуск сервиса и повторите попытку.');
    }

    const data = await response.json().catch(() => null);
    if (!response.ok)
        throw new Error(labels[data?.code] ?? statusMessages[response.status] ??
            `Запрос не выполнен (${response.status}). Повторите попытку.`);
    if (data === null) throw new Error('Tournament вернул пустой ответ. Повторите попытку.');
    return data;
}

async function listTournaments(signal) {
    const entries = [];
    let after;
    do {
        const query = new URLSearchParams({ limit: '100' });
        if (after) query.set('after', after);
        const page = await request(`/tournaments?${query}`, { signal });
        entries.push(...page);
        after = page.length === 100 ? page.at(-1).id : null;
    } while (after);
    return entries;
}

async function reload(selection = state.selection, { clear = false } = {}) {
    loadController?.abort();
    const controller = new AbortController();
    loadController = controller;
    if (clear) state.tournament = null;
    state.loading = true;
    state.error = '';
    render();

    try {
        const entries = await listTournaments(controller.signal);
        const id = selection === '' ? '' : entries.find(tournament => tournament.id === selection)?.id ??
            entries[0]?.id ?? '';
        const tournament = id ? await request(tournamentPath(id), { signal: controller.signal }) : null;
        if (controller.signal.aborted) return;
        Object.assign(state, { entries, selection: id, tournament });
    } catch (error) {
        if (!controller.signal.aborted) state.error = error.message;
    } finally {
        if (!controller.signal.aborted) {
            state.loading = false;
            render();
        }
    }
}

function viewName() {
    const name = location.hash.slice(1);
    return Object.hasOwn(views, name) ? name : 'overview';
}

function render() {
    const view = viewName();
    scheduleProgressRefresh();
    const [title, subtitle] = views[view];
    $('#page-title').textContent = title;
    $('#page-subtitle').textContent = subtitle;
    const tournament = state.tournament;
    $('#breadcrumb').textContent = tournament?.name ?? 'Математическая арена';
    $('#team-count').textContent = tournament?.teams.length ?? 0;
    $('#create-button').hidden = !organizer();
    $('#create-button').disabled = state.loading;
    $('#refresh-button').disabled = state.loading;
    const connection = $('#connection');
    connection.className = `connection ${state.loading ? '' : state.error ? 'offline' : 'online'}`;
    connection.lastChild.textContent = state.loading ? 'Подключение' : state.error ? 'Ошибка обновления' : 'Tournament на связи';

    const role = organizer() ? 'Организатор' : captain() ? 'Капитан' : state.account?.role === 'Operator' ? 'Оператор' : 'Зритель';
    $('#account-name').textContent = state.account?.id ?? role;
    $('#account-role').textContent = state.account ? role : 'Войти в Tournament';
    $('#account-button .avatar').textContent = role[0];

    for (const item of document.querySelectorAll('.nav-item')) {
        const active = item.dataset.view === view;
        item.classList.toggle('active', active);
        if (active) item.setAttribute('aria-current', 'page');
        else item.removeAttribute('aria-current');
    }

    selector.replaceChildren(new Option('Выберите турнир', ''),
        ...state.entries.map(item => new Option(item.name, item.id)));
    selector.value = state.selection ?? '';
    selector.disabled = state.loading || state.entries.length === 0;
    const content = $('#content');
    content.setAttribute('aria-busy', String(state.loading));
    const error = state.error ? `<p class="inline-error" role="alert">${escapeHtml(state.error)}</p>` : '';

    if (!tournament) {
        content.innerHTML = `${error}${state.loading ? '<div class="loading" role="status">Загружаем турниры…</div>' :
            `<section class="empty-start">
                <span class="math-large" aria-hidden="true">∑</span>
                <h2>${state.entries.length ? 'Выберите турнир' : 'Турниров пока нет'}</h2>
                ${!state.entries.length && !state.account ?
                    '<button type="button" class="button secondary" data-action="account">Войти в Tournament</button>' : ''}
            </section>`}`;
        return;
    }

    if (view === 'teams') content.innerHTML = error + teamsView(tournament, captain());
    else if (view === 'games') content.innerHTML = error + gamesView(tournament, editable(), owner());
    else content.innerHTML = error + overview(tournament, editable(), captain());
}

function scheduleProgressRefresh() {
    clearTimeout(progressTimer);
    const current = state.tournament;
    const preparing = current?.games.some(game => ['Preparing', 'Compensating'].includes(game.preparationStatus));
    const awaitingResults = owner() && current?.status === 'Running' &&
        (current.games.some(game => game.status === 'Running') || current.games.every(game => game.status === 'Completed'));
    if (state.loading || !(preparing || awaitingResults))
        return;

    progressTimer = setTimeout(async () => {
        if (dialog.open) {
            scheduleProgressRefresh();
            return;
        }
        const token = state.account?.token;
        try {
            const item = await request(tournamentPath(current.id), { token });
            if (state.tournament === current && token === state.account?.token && item.revision > current.revision) {
                state.tournament = item;
                render();
                return;
            }
        } catch {
            // The refresh button is still available if the connection drops.
        }
        if (state.tournament === current) scheduleProgressRefresh();
    }, 2000);
}

function setView(view) {
    if (location.hash !== `#${view}`) location.hash = view;
    else render();
}

function notice(message) {
    clearTimeout(toastTimer);
    const toast = $('#toast');
    toast.textContent = message;
    toast.hidden = false;
    toastTimer = setTimeout(() => { toast.hidden = true; }, 5000);
}

function showModal(title, html, action, { label = 'Сохранить', eyebrow = 'НАСТРОЙКА ТУРНИРА' } = {}) {
    if (state.loading || dialog.open) return false;
    $('#modal-title').textContent = title;
    $('#modal-eyebrow').textContent = eyebrow;
    $('#form-error').textContent = '';
    modalBody.onclick = null;
    modalBody.innerHTML = html;
    submit.textContent = label;
    modalAction = action;
    dialog.showModal();
    modalBody.querySelector('input:not([readonly]), textarea, select')?.focus();
    return true;
}

function accountModal() {
    showModal('Войти в Tournament', `
        ${input('Токен доступа к Tournament', 'token', '', 'password', 'required autocomplete="off" maxlength="256"')}
        <p class="form-note">Токен выдает администратор Tournament. После закрытия или обновления страницы потребуется войти снова.</p>
        ${state.account ? '<button type="button" class="button secondary" id="sign-out">Выйти из учётной записи</button>' : ''}
    `, async () => {
        const token = new FormData(form).get('token').trim();
        const account = await request('/session', { token });
        return async () => {
            state.account = { ...account, token };
            state.entries = [];
            await reload(state.selection || null, { clear: true });
        };
    }, { label: 'Войти', eyebrow: 'УЧЁТНАЯ ЗАПИСЬ' });

    const signOut = $('#sign-out');
    if (signOut) signOut.onclick = () => {
        if (submitting) return;
        dialog.close();
        state.account = null;
        state.entries = [];
        void reload(state.selection || null, { clear: true });
    };
}

function commandModal(title, html, build, { label, success, view } = {}) {
    const token = state.account?.token;
    let previous;
    return showModal(title, html, async () => {
        const { path, options } = build();
        const fingerprint = JSON.stringify({ path, options });
        if (previous?.fingerprint !== fingerprint)
            previous = { fingerprint, key: crypto.randomUUID() };

        // Preserve the key and revision when retrying the same form after a lost response.
        const result = await request(path, { ...options, token, key: previous.key });
        return async () => {
            if (view) setView(view);
            await reload(result.id);
            if (success) notice(success);
        };
    }, { label });
}

function createTournament() {
    if (!organizer()) return;
    commandModal('Новый турнир', settingsFields(), () => {
        const data = new FormData(form);
        return {
            path: '/tournaments',
            options: { method: 'POST', body: { id: data.get('id').trim(), ...readSettings(data) } }
        };
    }, { label: 'Создать турнир', success: 'Турнир создан.', view: 'games' });
}

function editTournament(tournament) {
    commandModal('Настройки турнира', settingsFields(tournament), () => ({
        path: tournamentPath(tournament.id),
        options: { method: 'PATCH', revision: tournament.revision, body: readSettings(new FormData(form), tournament) }
    }), { success: 'Настройки сохранены.' });
}

function editGame(tournament, game) {
    const opened = commandModal(game ? 'Изменить игру' : 'Добавить игру', gameFields(game), () => {
        const body = readGame(form);
        if (!game && tournament.games.some(item => item.config?.id === body.id))
            throw new Error('Игра с таким идентификатором уже существует.');
        return {
            path: `${tournamentPath(tournament.id)}/games/${encodeURIComponent(body.id)}`,
            options: { method: 'PUT', revision: tournament.revision, body }
        };
    }, { success: 'Игра сохранена.' });
    if (opened) enableGameFields(modalBody);
}

function editTeam(tournament, team) {
    const roster = [team.captain, ...team.members.filter(id => id !== team.captain)];
    const fields = [team.name, ...roster].map((value, i) =>
        `<label class="field"><span>${['Название', 'ID капитана', 'ID участника 2', 'ID участника 3', 'ID участника 4'][i]}</span>
         <input required name="entry" value="${escapeHtml(value)}"></label>`).join('');
    commandModal('Изменить команду', fields, () => {
        const [name, ...members] = new FormData(form).getAll('entry').map(value => value.trim());
        return { path: `${tournamentPath(tournament.id)}/teams/${encodeURIComponent(team.id)}`,
            options: { method: 'PUT', revision: tournament.revision,
                body: { id: team.id, name, captain: members[0], members } } };
    }, { success: 'Команда обновлена.', view: 'teams' });
}

function registerTeam(tournament) {
    const actor = state.account.id;
    commandModal('Зарегистрировать команду', registrationFields(actor), () => ({
        path: `${tournamentPath(tournament.id)}/teams`,
        options: { method: 'POST', revision: tournament.revision, body: readRegistration(new FormData(form), actor) }
    }), { label: 'Зарегистрировать', success: 'Команда зарегистрирована.', view: 'teams' });
}

function confirmCommand(tournament, { title, message, path, method = 'POST', success, label }) {
    commandModal(title, `<p class="form-note">${escapeHtml(message)}</p>`, () => ({
        path: `${tournamentPath(tournament.id)}${path}`,
        options: { method, revision: tournament.revision }
    }), { label, success });
}

function handleAction(button) {
    const action = button.dataset.action;
    if (action === 'account') return accountModal();
    const tournament = state.tournament;
    if (!tournament || state.loading) return;
    if (action === 'register' && captain() && tournament.status === 'Registration')
        return registerTeam(tournament);
    if (action === 'start-game' && owner() && tournament.status === 'Running') {
        return confirmCommand(tournament, {
            title: 'Начать подготовку игры?',
            message: 'Tournament зарезервирует таблицу и бланки. Если подготовка сорвётся, оба резерва будут освобождены.',
            path: `/games/${encodeURIComponent(button.dataset.gameId)}/start`,
            success: 'Подготовка игры запрошена.', label: 'Начать подготовку'
        });
    }
    if (!editable()) return;
    if (action === 'edit-team' && tournament.status === 'Registration')
        return editTeam(tournament, tournament.teams[Number(button.dataset.team)]);

    const game = tournament.games.find(item => item.config?.id === button.dataset.gameId)?.config;
    switch (action) {
        case 'settings':
            return editTournament(tournament);
        case 'add-game':
            return editGame(tournament);
        case 'edit-game':
            if (game) return editGame(tournament, game);
            return;
        case 'delete-game':
            if (game) return confirmCommand(tournament, {
                title: 'Удалить игру?', message: `Игра «${game.type}» будет удалена из программы турнира.`,
                path: `/games/${encodeURIComponent(game.id)}`, method: 'DELETE', success: 'Игра удалена.', label: 'Удалить'
            });
            return;
        case 'publish':
            return confirmCommand(tournament, {
                title: 'Открыть регистрацию?', message: 'Турнир станет публичным, а капитаны смогут регистрировать команды.',
                path: '/publish', success: 'Регистрация открыта.', label: 'Опубликовать'
            });
        case 'start':
            return confirmCommand(tournament, {
                title: 'Начать турнир?', message: 'Регистрация завершится, редактирование игр и регламента закроется.',
                path: '/start', success: 'Турнир начался.', label: 'Начать турнир'
            });
    }
}

form.addEventListener('submit', async event => {
    event.preventDefault();
    if (submitting || !modalAction) return;
    submitting = true;
    submit.disabled = true;
    const errorBox = $('#form-error');
    errorBox.textContent = '';
    try {
        const after = await modalAction();
        dialog.close();
        await after();
    } catch (error) {
        errorBox.textContent = error.message;
    } finally {
        submitting = false;
        submit.disabled = false;
    }
});

dialog.addEventListener('close', () => {
    // Drop password fields and form values as soon as the dialog closes.
    modalBody.replaceChildren();
    modalAction = null;
});
dialog.addEventListener('cancel', event => { if (submitting) event.preventDefault(); });

function closeModal() {
    if (!submitting) dialog.close();
}

$('#close-modal').onclick = closeModal;
$('#cancel-modal').onclick = closeModal;
$('#account-button').onclick = accountModal;
$('#create-button').onclick = createTournament;
$('#refresh-button').onclick = () => { void reload(); };
selector.onchange = event => { void reload(event.target.value, { clear: true }); };

document.addEventListener('click', event => {
    const view = event.target.closest('button[data-view]')?.dataset.view;
    if (view) setView(view);
    const action = event.target.closest('button[data-action]:not(:disabled)');
    if (action) handleAction(action);
});
window.addEventListener('hashchange', render);

void reload();