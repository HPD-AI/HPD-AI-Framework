import type { Meta, StoryObj } from '@storybook/svelte-vite';
import ModelPickerDemo from './ModelPickerDemo.svelte';

const meta = {
  title: 'Thread/ModelPicker',
  component: ModelPickerDemo,
  tags: ['autodocs'],
  argTypes: {
    layout: {
      control: { type: 'inline-radio' },
      options: ['columns', 'list'],
      description: 'App-owned arrangement of the same parts: providers then models, or one flat list.',
    },
    renderMode: {
      control: { type: 'inline-radio' },
      options: ['default', 'children'],
      description: 'Uses the default item button or a children snippet.',
    },
  },
} satisfies Meta<ModelPickerDemo>;

export default meta;

type Story = StoryObj<typeof meta>;

export const Columns: Story = {
  args: {
    layout: 'columns',
    renderMode: 'children',
  },
};

export const FlatList: Story = {
  args: {
    layout: 'list',
    renderMode: 'children',
  },
};

export const DefaultRendering: Story = {
  args: {
    layout: 'list',
    renderMode: 'default',
  },
};
