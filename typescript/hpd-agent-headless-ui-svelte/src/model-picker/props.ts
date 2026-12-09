import type {
  ModelPickerClearElementProps,
  ModelPickerItemElementProps,
  ModelPickerRootElementProps,
  ModelPickerSettingElementProps,
} from './types.js';
import { mergeProps } from '../thread-composer/index.js';

export function createModelPickerRootElementProps(options: {
  empty: boolean;
  restProps: Record<string, unknown>;
}): ModelPickerRootElementProps {
  return mergeProps(options.restProps, {
    'data-empty': options.empty ? '' : undefined,
    'data-hpd-model-picker-root': '',
  }) as unknown as ModelPickerRootElementProps;
}

export function createModelPickerItemElementProps(options: {
  onClick: (event: MouseEvent) => void;
  restProps: Record<string, unknown>;
  selected: boolean;
}): ModelPickerItemElementProps {
  return mergeProps(options.restProps, {
    'aria-pressed': options.selected,
    'data-hpd-model-picker-item': '',
    'data-selected': options.selected ? '' : undefined,
    onclick: options.onClick,
    type: 'button',
  }) as unknown as ModelPickerItemElementProps;
}

export function createModelPickerSettingElementProps(options: {
  key: string;
  set: boolean;
}): ModelPickerSettingElementProps {
  return {
    'data-hpd-model-picker-setting': '',
    'data-key': options.key,
    'data-set': options.set ? '' : undefined,
  };
}

export function createModelPickerClearElementProps(options: {
  empty: boolean;
  onClick: (event: MouseEvent) => void;
  restProps: Record<string, unknown>;
}): ModelPickerClearElementProps {
  return mergeProps(options.restProps, {
    'data-empty': options.empty ? '' : undefined,
    'data-hpd-model-picker-clear': '',
    onclick: options.onClick,
    type: 'button',
  }) as unknown as ModelPickerClearElementProps;
}
