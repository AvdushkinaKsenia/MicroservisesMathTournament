# Индекс промптов

Файлы сгруппированы по сервисам и этапам работы. Для проверки текущего проекта используйте [сценарий сквозного тестирования](integration/02-final-end-to-end-test.md) и актуальные версии из [настроек интеграционной сборки](../../integration/assemble.py).

## Проект и старт

- [Стартовое задание по обследованию и плану нового проекта](project/00-project-start-and-repository-plan.md)

Это задание относится к обследованию исходного проекта, согласованию архитектуры и плану создания нового репозитория. Оно не является отдельным первоначальным промптом на реализацию всего Tournament.

## Tournament

- [Доработки после ревью — короткая версия](tournament/01-tournament-review-fixes-short.md)
- [Доработка Tournament и подготовка к интеграции](tournament/02-tournament-review-and-integration.md)
- [Согласование диапазонов баллов и совместимости со Scores](tournament/03-score-range-compatibility-with-scores.md)

Отдельного первичного задания на реализацию Tournament среди предоставленных материалов нет. Есть стартовое проектное задание и задания на последующие исправления и интеграцию.

## Scores и Simulator

- [Первоначальный промпт Scores](scores/01-scores-initial-prompt.md)
- [Доработки Scores после ревью — короткая версия](scores/02-scores-review-fixes-short.md)
- [Доработки Scores и Simulator после ревью — подробная версия](scores/03-scores-review-fixes-detailed.md)
- [Апелляции, выбор жюри, повторная доставка и порядок событий в Simulator](scores/04-simulator-appeals-jury-and-redelivery.md)
- [Исходное задание из PR №8](https://github.com/AvdushkinaKsenia/MicroservisesMathTournament/blob/d1384603d6a6cf4676329e096f0cf8a67c85dcb1/docs/prompts/scores/00-original-scores-brief.md) — сохранённый текст задачи на разработку Scores.
- [История заменённых вердиктов и LSP](https://github.com/AvdushkinaKsenia/MicroservisesMathTournament/blob/d1384603d6a6cf4676329e096f0cf8a67c85dcb1/docs/prompts/scores/05-superseded-verdicts-lsp.md) — задание на исправление замечания и регрессии по восстановлению и SSE.

## Results

- [Первоначальный промпт Results](results/01-results-initial-prompt.md)
- [Критические исправления, Quarantine, тесты, Dockerfile и TwoPhaseLab](results/02-results-critical-fixes-quarantine-and-twophase-lab.md)
- [Восстановление финализации и подключение тестов к CI](results/03-results-finalization-recovery-and-ci-followup.md)

## Интеграция

- [Общая инфраструктура, Compose, CAP, frontend и CI](integration/01-shared-infrastructure-compose-cap-and-frontend.md)
- [Финальное сквозное тестирование](integration/02-final-end-to-end-test.md)
- [SSE при исчерпании подписок, оптимизация запросов итогов и повторная интеграция](integration/03-sse-capacity-and-review-followup.md) — PR №10, после ревью.
- [Финальное критическое код-ревью](integration/04-final-integration-code-review.md) — PR №10, после исправлений SSE.
- [Официальные итоги и дедлайн SSE-теста](integration/05-official-results-and-sse-test-deadline.md) — PR №10, исправления по итогам ревью.
- [Комплексная доработка после ревью Results, Scores и интеграции](integration/06-cross-service-review-followup.md) — PR №8, №9 и №10.
- [Независимая доставка Results, снимок зачёта и WinnerDetermined](integration/07-results-review-and-delivery.md)
- [Дополнительная проверка отказоустойчивости Outbox Results](integration/08-results-outbox-reliability.md)
- [Tournament и эксплуатационные сценарии](integration/09-operational-scenarios.md)

## Документация

- [Редактирование handoff-промптов Scores и Results](documentation/01-edit-handoff-scores-and-results-prompts.md)

## Материалы для разбора проекта

- [Границы сервисов и владение данными](../ARCHITECTURE.md#2-границы-и-зависимости) — общая архитектура.
- [Инварианты финализации игры и турнира](results/01-results-initial-prompt.md#контракты-и-порядок-реализации) — Results, PR №9, исходные требования.
- [Сценарии отказов и восстановления](integration/02-final-end-to-end-test.md) — интеграция, PR №10, сквозная проверка.
