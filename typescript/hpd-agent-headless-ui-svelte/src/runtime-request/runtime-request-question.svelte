<svelte:options runes={true} />

<script lang="ts">
  import type { AgentQuestion, QuestionAnswer } from '@hpd-research/hpd-agent-headless-ui';
  import {
    createRuntimeRequestActions,
    createRuntimeRequestActionProps,
    createRuntimeRequestKindElementProps,
  } from './props.js';
  import type { RuntimeRequestLeafProps } from './types.js';

  let {
    actions: providedActions,
    actionProps: providedActionProps,
    children,
    item,
    onAnswer,
    thread,
    ...restProps
  }: RuntimeRequestLeafProps = $props();

  // Per question id: the options picked, and the text typed as another answer.
  let selected = $state<Record<string, string[]>>({});
  let customText = $state<Record<string, string>>({});

  const questions = $derived<AgentQuestion[]>(item.kind === 'question' ? item.request.questions : []);
  const answers = $derived(readAnswers());
  // Every question needs an option or text before the questions can be answered together.
  const complete = $derived(answers.length > 0 &&
    answers.every((answer) => answer.selectedOptionIds.length > 0 || Boolean(answer.customText)));
  const actions = $derived(providedActions ?? createRuntimeRequestActions(item, thread));
  const canUseActions = $derived(Boolean(thread || providedActions));
  const actionProps = $derived(providedActionProps ?? createRuntimeRequestActionProps({
    canApprove: false,
    canDeny: false,
    canSubmit: canUseActions && item.kind === 'question' && complete,
    onApproveClick: (event) => event.preventDefault(),
    onDenyClick: (event) => event.preventDefault(),
  }));
  const kindProps = $derived(createRuntimeRequestKindElementProps({ item, restProps }));

  function readAnswers(): QuestionAnswer[] {
    return questions.map((question) => {
      const selectedOptionIds = [...(selected[question.id] ?? [])];
      const text = (customText[question.id] ?? '').trim();
      return text
        ? { questionId: question.id, selectedOptionIds, customText: text }
        : { questionId: question.id, selectedOptionIds };
    });
  }

  function isSelected(questionId: string, optionId: string): boolean {
    return (selected[questionId] ?? []).includes(optionId);
  }

  function toggle(question: AgentQuestion, optionId: string) {
    const current = selected[question.id] ?? [];
    const next = current.includes(optionId)
      ? current.filter((id) => id !== optionId)
      : question.multiple ? [...current, optionId] : [optionId];
    selected = { ...selected, [question.id]: next };
  }

  async function answer(value: QuestionAnswer[]) {
    await actions.answerQuestions(value);
    await onAnswer?.({ item, answers: value, outcome: 'Answered' });
  }

  function submitAnswers(event: SubmitEvent) {
    event.preventDefault();
    if (!complete) return;
    void answer(answers);
  }
</script>

<div {...kindProps}>
  {#if children}
    {@render children({ item, actions, actionProps, props: kindProps })}
  {:else}
    <form data-hpd-runtime-request-form onsubmit={submitAnswers}>
      {#each questions as question (question.id)}
        <fieldset data-hpd-runtime-request-question data-question-id={question.id}>
          {#if question.header}
            <legend>{question.header}</legend>
          {/if}
          <p>{question.text}</p>

          {#if question.options?.length}
            <div data-hpd-runtime-request-options data-multiple={question.multiple ? '' : undefined}>
              {#each question.options as option (option.id)}
                <button
                  type="button"
                  aria-pressed={isSelected(question.id, option.id)}
                  data-option-id={option.id}
                  data-recommended={question.recommendedOptionId === option.id ? '' : undefined}
                  title={option.description ?? undefined}
                  onclick={() => {
                    toggle(question, option.id);
                  }}
                >
                  {option.label}
                </button>
              {/each}
            </div>
          {/if}

          <label data-hpd-runtime-request-field>
            {question.options?.length ? 'Other' : 'Answer'}
            <input
              value={customText[question.id] ?? ''}
              oninput={(event) => {
                customText = { ...customText, [question.id]: event.currentTarget.value };
              }}
            />
          </label>
        </fieldset>
      {/each}
      <button {...actionProps.submit}>Submit</button>
    </form>
  {/if}
</div>
