// Makes the stylesheet of the evaluation report (EvaluationReport.WriteHtmlAsync) from Studio's design and the classes its page uses.
import { readFile, writeFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { compile, optimize } from '@tailwindcss/node';
import { Scanner } from '@tailwindcss/oxide';

const here = dirname(fileURLToPath(import.meta.url));
const batch = join(here, '../../../dotnet/HPD-Agent.Framework/src/HPD-Agent.Evaluations/Batch');
const page = await readFile(join(batch, 'EvaluationReportPage.cs'), 'utf8');

const source = '@import "tailwindcss" source(none);\n@import "@hpd-research/hpd-studio-design/styles.css";\n';
const compiler = await compile(source, { base: here, onDependency() {} });
const classes = new Scanner({ sources: [] }).scanFiles([{ content: page, extension: 'html' }]);
const css = optimize(compiler.build(classes), { minify: true }).code.trim();

const file = join(batch, 'EvaluationReportPage.css');
if (process.argv.includes('--check')) {
  if ((await readFile(file, 'utf8')).trim() !== css) throw new Error('EvaluationReportPage.css is out of date. Run: npm run build:evaluation-report');
} else {
  await writeFile(file, css + '\n');
}
