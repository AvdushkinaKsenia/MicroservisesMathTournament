import { escapeHtml, icon } from './ui.js';

const idPattern = 'pattern="[A-Za-z0-9_\\-]+" maxlength="64" required';
const nameRules = 'maxlength="120" required';

export function input(label, name, value = '', type = 'text', rules = '') {
    return `<label class="field"><span class="field-label">${label}</span>
        <input name="${name}" value="${escapeHtml(value)}" type="${type}" ${rules}>
    </label>`;
}

function textarea(label, name, value, rules) {
    return `<label class="field"><span class="field-label">${label}</span>
        <textarea name="${name}" ${rules}>${escapeHtml(value)}</textarea>
    </label>`;
}

function localDate(value) {
    const date = new Date(value);
    return new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0, 19);
}

export function settingsFields(tournament) {
    const starts = tournament?.starts ?? new Date();
    const ends = tournament?.ends ?? new Date(Date.now() + 24 * 60 * 60 * 1000);

    return `${input('Название турнира', 'name', tournament?.name, 'text', nameRules)}
        ${tournament ? '' : input('Идентификатор турнира', 'id', '', 'text', idPattern)}
        <div class="field-grid">
            ${input('Начало', 'starts', localDate(starts), 'datetime-local', 'step="1" required')}
            ${input('Окончание', 'ends', localDate(ends), 'datetime-local', 'step="1" required')}
        </div><div class="spacer"></div>
        ${textarea('Регламент', 'regulation', tournament?.regulation ?? '', 'maxlength="4096"')}
        ${input('Идентификаторы жюри через запятую', 'jury', tournament?.jury?.join(', '), 'text', 'required')}
        ${input('Старший жюри', 'senior', tournament?.senior, 'text', idPattern)}`;
}

const value = (form, key) => String(form.get(key) ?? '').trim();

export function readSettings(form, tournament) {
    const date = key => {
        const entered = value(form, key);
        const original = tournament?.[key];
        return original && entered === localDate(original) ? original : new Date(entered).toISOString();
    };
    return {
        name: value(form, 'name'),
        starts: date('starts'),
        ends: date('ends'),
        regulation: value(form, 'regulation'),
        jury: value(form, 'jury').split(',').map(item => item.trim()).filter(Boolean),
        senior: value(form, 'senior')
    };
}

function taskFields(task = {}) {
    return `<div class="task-editor" data-task>
        <div class="task-editor-heading"><strong>Задача</strong><button type="button" data-remove-row>Удалить задачу</button></div>
        ${input('Идентификатор задачи', 'task-id', task.id, 'text', idPattern)}
        ${textarea('Условие', 'statement', task.statement ?? '', 'maxlength="4096" required')}
        ${textarea('Эталон ответа', 'reference', task.reference ?? '', 'maxlength="4096" required')}
        <div class="field-grid">
            ${input('За верный ответ', 'correct', task.correct ?? 10, 'number', 'step="any" required')}
            ${input('За неверный ответ', 'incorrect', task.incorrect ?? 0, 'number', 'step="any" required')}
        </div>
    </div>`;
}

function modifierFields(id = '', multiplier = 1) {
    return `<div class="task-editor" data-modifier>
        <div class="task-editor-heading"><strong>Бланк</strong><button type="button" data-remove-row>Удалить бланк</button></div>
        <div class="field-grid">
            ${input('Идентификатор бланка', 'form-id', id, 'text', idPattern)}
            ${input('Множитель', 'multiplier', multiplier, 'number', 'step="any" required')}
        </div>
    </div>`;
}

export function gameFields(game) {
    return `${input('Идентификатор игры', 'game-id', game?.id, 'text', `${idPattern}${game ? ' readonly' : ''}`)}
        ${input('Название или тип игры', 'type', game?.type, 'text', nameRules)}
        <div class="field-grid">
            ${input('Срок сдачи решений, с', 'solution-seconds', game?.solutionSeconds ?? 300, 'number', 'min="1" max="2147483647" required')}
            ${input('После сдачи решений на апелляции, с', 'appeal-seconds', game ? game.appealSeconds - game.solutionSeconds : 3600, 'number', 'min="0" max="2147483647" required')}
        </div>
        <h3 class="subsection-title">Задачи</h3>
        <div data-rows="task">${(game?.tasks ?? [{}]).map(taskFields).join('')}</div>
        <button type="button" class="button secondary" data-add-row="task">${icon('plus')}Добавить задачу</button>
        <h3 class="subsection-title">Множители бланков</h3>
        <div data-rows="modifier">${Object.entries(game?.modifiers ?? { normal: 1 }).map(([id, multiplier]) =>
            modifierFields(id, multiplier)).join('')}</div>
        <button type="button" class="button secondary" data-add-row="modifier">${icon('plus')}Добавить бланк</button>`;
}

export function enableGameFields(container) {
    const updateButtons = () => {
        for (const [kind, limit] of [['task', 32], ['modifier', 16]]) {
            const rows = [...container.querySelectorAll(`[data-${kind}]`)];
            container.querySelector(`[data-add-row="${kind}"]`).disabled = rows.length >= limit;
            rows.forEach(row => row.querySelector('[data-remove-row]').disabled = rows.length === 1);
        }
    };
    container.onclick = event => {
        const add = event.target.closest('[data-add-row]')?.dataset.addRow;
        if (add) {
            const rows = container.querySelector(`[data-rows="${add}"]`);
            rows.insertAdjacentHTML('beforeend', add === 'task' ? taskFields() : modifierFields());
            rows.lastElementChild.querySelector('input').focus();
        }
        const remove = event.target.closest('[data-remove-row]');
        if (remove) {
            const row = remove.closest('[data-task], [data-modifier]');
            const neighbour = row.nextElementSibling ?? row.previousElementSibling;
            row.remove();
            neighbour?.querySelector('input').focus();
        }
        updateButtons();
    };
    updateButtons();
}

export function readGame(form) {
    const read = (row, name) => row.querySelector(`[name="${name}"]`).value.trim();
    const tasks = [...form.querySelectorAll('[data-task]')].map(row => ({
        id: read(row, 'task-id'), statement: read(row, 'statement'), reference: read(row, 'reference'),
        correct: Number(read(row, 'correct')), incorrect: Number(read(row, 'incorrect'))
    }));
    const modifiers = [...form.querySelectorAll('[data-modifier]')].map(row =>
        [read(row, 'form-id'), Number(read(row, 'multiplier'))]);
    if (new Set(modifiers.map(([id]) => id)).size !== modifiers.length)
        throw new Error('Идентификаторы бланков должны отличаться.');
    if (modifiers.some(([, multiplier]) => multiplier <= 0))
        throw new Error('Каждый множитель должен быть больше нуля.');

    const data = new FormData(form);
    return {
        id: value(data, 'game-id'), type: value(data, 'type'), tasks, modifiers: Object.fromEntries(modifiers),
        solutionSeconds: Number(data.get('solution-seconds')), appealSeconds: Number(data.get('solution-seconds')) + Number(data.get('appeal-seconds'))
    };
}

export function registrationFields(captain) {
    return `${input('Название команды', 'name', '', 'text', nameRules)}
        ${input('Идентификатор команды', 'id', '', 'text', idPattern)}
        ${input('Капитан', 'captain', captain, 'text', 'readonly')}
        ${[1, 2, 3].map(index => input(`Идентификатор участника ${index}`, `member-${index}`, '', 'text', idPattern)).join('')}`;
}

export function readRegistration(form, captain) {
    return {
        id: value(form, 'id'), name: value(form, 'name'), captain,
        members: [captain, ...[1, 2, 3].map(index => value(form, `member-${index}`))]
    };
}