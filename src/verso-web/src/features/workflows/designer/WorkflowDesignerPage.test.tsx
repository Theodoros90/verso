import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { routes } from '@/app/routes'
import type { NodeTypeDto, WorkflowIssueDto } from '@/lib/api/generated'
import { replaySettings } from './useTestReplay'

vi.mock('@microsoft/signalr', async () => (await import('@/test/fakeHub')).fakeSignalR)

const WF = '11111111-1111-1111-1111-111111111111'
const TPL = '22222222-2222-2222-2222-222222222222'

const nodeTypes: NodeTypeDto[] = [
  {
    type: 'api-trigger', label: 'API submission', category: 'input', description: 'Starts a run when a system posts JSON to a URL.',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', title: 'Path', 'x-widget': 'endpoint-path' },
        auth: { type: 'string', title: 'Authentication method', enum: ['none', 'hmac-sha256'], 'x-enumLabels': ['None', 'HMAC SHA-256 signature'] },
        expectedSchema: { type: 'string', title: 'Expected JSON schema', 'x-widget': 'json' },
        samplePayload: { type: 'string', title: 'Sample JSON payload', 'x-widget': 'json' },
      },
      required: ['path', 'auth'],
    },
    defaults: { path: '/hooks/invoices', auth: 'hmac-sha256', expectedSchema: '', samplePayload: '' },
  },
  {
    type: 'erp-connector', label: 'ERP connector', category: 'input', description: 'Reads records from SAP, Dynamics or Oracle.',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        system: { type: 'string', title: 'System', enum: ['dynamics-365', 'oracle-netsuite'], 'x-enumLabels': ['Microsoft Dynamics 365', 'Oracle NetSuite'] },
        entity: { type: 'string', title: 'Record type' },
        mode: { type: 'string', title: 'Start a run', enum: ['on-post', 'nightly'], 'x-enumLabels': ['When a record is posted', 'Nightly batch'] },
      },
      required: ['system', 'entity', 'mode'],
    },
    defaults: { system: 'dynamics-365', entity: 'Invoices', mode: 'on-post' },
  },
  {
    type: 'file-upload', label: 'File upload', category: 'input', description: 'Someone uploads a file in Verso or the portal.',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        accept: { type: 'string', title: 'Accepted file types' },
        maxSize: { type: 'string', title: 'Largest file', enum: ['1mb', '10mb', '25mb'], 'x-enumLabels': ['1 MB', '10 MB', '25 MB'] },
        who: { type: 'string', title: 'Who can upload', enum: ['staff'], 'x-enumLabels': ['Signed-in staff'] },
      },
      required: ['accept', 'maxSize', 'who'],
    },
    defaults: { accept: 'PDF, XML, CSV', maxSize: '25mb', who: 'staff' },
  },
  {
    type: 'sftp-folder', label: 'SFTP folder', category: 'input', description: 'Picks up files from a watched folder.',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        host: { type: 'string', title: 'Host', 'x-widget': 'mono' },
        folder: { type: 'string', title: 'Folder', 'x-widget': 'mono' },
        pattern: { type: 'string', title: 'File pattern', 'x-widget': 'mono' },
        poll: { type: 'string', title: 'Check for files', enum: ['every-minute', 'every-5-minutes'], 'x-enumLabels': ['Every minute', 'Every 5 minutes'] },
      },
      required: ['host', 'folder', 'poll'],
    },
    defaults: { host: '', folder: '/inbound', pattern: '*.xml', poll: 'every-5-minutes' },
  },
  {
    type: 'email-inbox', label: 'Email inbox', category: 'input', description: 'Starts a run from an incoming email (simulated).',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        mailbox: { type: 'string', title: 'Mailbox', 'x-widget': 'mono' },
        folder: { type: 'string', title: 'Folder' },
        attachments: { type: 'boolean', title: 'Include attachments' },
      },
      required: ['mailbox', 'folder'],
    },
    defaults: { mailbox: 'accounts@example.com', folder: 'Inbox', attachments: true },
  },
  {
    type: 'database-query', label: 'Database query', category: 'input', description: 'Starts a run from a read-only query (simulated).',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        conn: { type: 'string', title: 'Connection' },
        query: { type: 'string', title: 'Read-only query', 'x-widget': 'multiline' },
        params: { type: 'string', title: 'Parameters (JSON)', 'x-widget': 'json' },
      },
      required: ['conn', 'query', 'params'],
    },
    defaults: { conn: 'Core banking', query: 'SELECT * FROM customers WHERE customer_id = :customerId', params: '{"customerId":"C-001"}' },
  },
  {
    type: 'form-submission', label: 'Form submission', category: 'input', description: 'Starts a run from data entered in a form (simulated).',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        name: { type: 'string', title: 'Form name' },
        access: { type: 'string', title: 'Access', enum: ['staff', 'portal-customers'], 'x-enumLabels': ['Signed-in staff', 'Portal customers'] },
        sample: { type: 'string', title: 'Sample submission (JSON)', 'x-widget': 'json' },
      },
      required: ['name', 'access', 'sample'],
    },
    defaults: { name: 'Agreement request', access: 'staff', sample: '{"customerId":"C-001"}' },
  },
  {
    type: 'lookup-enrich', label: 'Lookup / enrich data', category: 'process', description: 'Looks a record up by a key (simulated).',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'found', label: 'Found', required: true }, { id: 'missing', label: 'Not found', required: false }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        conn: { type: 'string', title: 'Connection' },
        key: { type: 'string', title: 'Lookup key field', 'x-widget': 'data-path' },
        destination: { type: 'string', title: 'Result field', 'x-widget': 'data-path' },
        missing: { type: 'string', title: 'If no match', enum: ['continue', 'fail'], 'x-enumLabels': ['Continue with empty result', 'Fail the run'] },
      },
      required: ['conn', 'key', 'destination', 'missing'],
    },
    defaults: { conn: 'Microsoft Dynamics 365', key: 'customer.id', destination: 'customer.profile', missing: 'continue' },
  },
  {
    type: 'deduplicate', label: 'Deduplicate', category: 'process', description: 'Detects duplicate records (simulated).',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'unique', label: 'Unique', required: true }, { id: 'duplicate', label: 'Duplicate', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        key: { type: 'string', title: 'Business key field', 'x-widget': 'data-path' },
        scope: { type: 'string', title: 'Scope', enum: ['current-batch', 'across-runs'], 'x-enumLabels': ['Current batch', 'Across runs'] },
        retention: { type: 'string', title: 'Across-run retention', enum: ['1d', '7d', '30d', '90d'], 'x-enumLabels': ['1 day', '7 days', '30 days', '90 days'] },
        preview: { type: 'string', title: 'Preview outcome', enum: ['unique', 'duplicate'], 'x-enumLabels': ['Unique', 'Duplicate'] },
      },
      required: ['key', 'scope', 'retention', 'preview'],
    },
    defaults: { key: 'invoice.number', scope: 'current-batch', retention: '30d', preview: 'unique' },
  },
  {
    type: 'parallel-branches', label: 'Parallel branches', category: 'logic', description: 'Fans out to two independent paths.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'branch-a', label: 'Branch A', required: true }, { id: 'branch-b', label: 'Branch B', required: true }],
    configSchema: { type: 'object', properties: { name: { type: 'string', title: 'Branch group name' } }, required: ['name'] },
    defaults: { name: 'Independent tasks' },
  },
  {
    type: 'wait-branches', label: 'Wait for branches', category: 'logic', description: 'Joins the two paths of a Parallel branches step.',
    inputs: [{ id: 'branch-a', label: 'Branch A', required: true }, { id: 'branch-b', label: 'Branch B', required: true }],
    outputs: [{ id: 'out', label: 'Continue', required: true }],
    configSchema: { type: 'object', properties: { name: { type: 'string', title: 'Join name' } }, required: [] },
    defaults: { name: 'Both paths done' },
  },
  {
    type: 'wait-event', label: 'Wait for event', category: 'logic', description: 'Waits for an event (simulated).',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'received', label: 'Received', required: true }, { id: 'timeout', label: 'Timed out', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        event: { type: 'string', title: 'Event name', 'x-widget': 'mono' },
        correlation: { type: 'string', title: 'Correlation key field', 'x-widget': 'data-path' },
        timeout: { type: 'string', title: 'Maximum wait', enum: ['1h', '24h', '7d', '30d'], 'x-enumLabels': ['1 hour', '24 hours', '7 days', '30 days'] },
        preview: { type: 'string', title: 'Preview outcome', enum: ['received', 'timeout'], 'x-enumLabels': ['Received', 'Timed out'] },
      },
      required: ['event', 'correlation', 'timeout', 'preview'],
    },
    defaults: { event: 'signature.completed', correlation: 'document.id', timeout: '7d', preview: 'received' },
  },
  {
    type: 'scheduled-trigger', label: 'Scheduled trigger', category: 'input', description: 'Runs at fixed times.',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        cron: { type: 'string', title: 'Cron expression', 'x-widget': 'mono' },
        tz: { type: 'string', title: 'Time zone', enum: ['Europe/Nicosia', 'UTC'], 'x-enumLabels': ['Europe/Nicosia', 'UTC'] },
      },
      required: ['cron', 'tz'],
    },
    defaults: { cron: '0 1 * * *', tz: 'Europe/Nicosia' },
  },
  {
    type: 'manual-trigger', label: 'Manual trigger', category: 'input', description: 'Someone starts a run from Verso.',
    inputs: [], outputs: [{ id: 'out', label: 'Out', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        who: { type: 'string', title: 'Who can start it', enum: ['template-leads', 'workspace'], 'x-enumLabels': ['Template leads', 'Anyone in the workspace'] },
        ask: { type: 'string', title: 'Ask for' },
      },
      required: ['who'],
    },
    defaults: { who: 'template-leads', ask: 'Invoice number' },
  },
  {
    type: 'validate', label: 'Validate data', category: 'process', description: 'Checks required fields.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'valid', label: 'Valid', required: true }, { id: 'invalid', label: 'Invalid', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        required: { type: 'array', title: 'Required fields', items: { type: 'string', title: 'Field', 'x-widget': 'data-path' } },
        types: { type: 'array', title: 'Field type checks', items: { type: 'object', properties: { field: { type: 'string', title: 'Field', 'x-widget': 'data-path' }, type: { type: 'string', title: 'Expected type', enum: ['text', 'date'], 'x-enumLabels': ['Text', 'Date (YYYY-MM-DD)'] } } } },
      },
      required: ['required', 'types'],
    },
    defaults: { required: [], types: [] },
  },
  {
    type: 'generate-pdf', label: 'Generate PDF', category: 'doc', description: 'Renders a template.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'success', label: 'Success', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        templateId: { type: 'string', title: 'Template', 'x-widget': 'template' },
        templateVersion: { type: 'string', title: 'Template version', 'x-widget': 'template-version' },
        fileName: { type: 'string', title: 'Output filename pattern', 'x-widget': 'pattern' },
      },
      required: ['templateId', 'templateVersion', 'fileName'],
    },
    defaults: { templateId: '', templateVersion: 'latest-published', fileName: '{{invoice.number}}.pdf' },
  },
  {
    type: 'generate-docx', label: 'Generate DOCX', category: 'doc', description: 'Renders an editable Word document.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'success', label: 'Success', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        templateId: { type: 'string', title: 'Template', 'x-widget': 'template' },
        templateVersion: { type: 'string', title: 'Template version', 'x-widget': 'template-version' },
        fileName: { type: 'string', title: 'Output filename pattern', 'x-widget': 'pattern' },
        protect: { type: 'string', title: 'Editing', enum: ['allow', 'trackedChanges', 'readOnly'], 'x-enumLabels': ['Allow edits', 'Tracked changes only', 'Read only'] },
      },
      required: ['templateId', 'templateVersion', 'fileName', 'protect'],
    },
    defaults: { templateId: '', templateVersion: 'latest-published', fileName: '{{invoice.number}}.docx', protect: 'allow' },
  },
  {
    type: 'generate-email', label: 'Generate HTML email', category: 'doc', description: 'Builds an HTML email body.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'success', label: 'Success', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        layout: { type: 'string', title: 'Email layout', enum: ['invoice', 'statement', 'reminder'], 'x-enumLabels': ['Invoice email', 'Statement ready', 'Payment reminder'] },
        subject: { type: 'string', title: 'Subject', 'x-widget': 'pattern' },
        body: { type: 'string', title: 'Body', 'x-widget': 'multiline' },
        darkMode: { type: 'boolean', title: 'Support dark mode' },
      },
      required: ['layout', 'subject', 'body', 'darkMode'],
    },
    defaults: { layout: 'invoice', subject: 'Invoice {{invoice.number}}', body: 'Dear {{customer.name}},', darkMode: true },
  },
  {
    type: 'combine-pdfs', label: 'Combine PDFs', category: 'doc', description: 'Joins the PDFs this run generated into one.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'success', label: 'Success', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        order: { type: 'string', title: 'Page order', enum: ['generated', 'reverse'], 'x-enumLabels': ['In the order generated', 'Last generated first'] },
        bookmarks: { type: 'boolean', title: 'Add bookmarks' },
        fileName: { type: 'string', title: 'Output filename pattern', 'x-widget': 'pattern' },
      },
      required: ['order', 'bookmarks', 'fileName'],
    },
    defaults: { order: 'generated', bookmarks: true, fileName: '{{invoice.number}}-pack.pdf' },
  },
  {
    type: 'protect-pdf', label: 'Protect PDF', category: 'doc', description: 'Locks the run\'s PDF with a password.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'success', label: 'Success', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        password: { type: 'string', title: 'Password', enum: ['generated', 'data'], 'x-enumLabels': ['Generated by Verso', "Built from the run's data"] },
        length: { type: 'integer', title: 'Password length', minimum: 8, maximum: 32, 'x-showWhen': { field: 'password', equals: 'generated' } },
        passwordTemplate: { type: 'string', title: 'Password from the data', maxLength: 200, 'x-widget': 'pattern', 'x-showWhen': { field: 'password', equals: 'data' } },
        resultName: { type: 'string', title: 'Result name', 'x-showWhen': { field: 'password', equals: 'generated' } },
        allowPrint: { type: 'boolean', title: 'Allow printing' },
        allowCopy: { type: 'boolean', title: 'Allow copying text' },
        fileName: { type: 'string', title: 'Output filename pattern (optional)', 'x-widget': 'pattern' },
      },
      required: ['password'],
    },
    defaults: { password: 'generated', length: 12, resultName: 'protection', allowPrint: true, allowCopy: false, fileName: '' },
  },
  {
    type: 'send-email', label: 'Send email', category: 'output', description: 'Emails a message through the bank relay.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'sent', label: 'Sent', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        to: { type: 'string', title: 'To', 'x-widget': 'pattern' },
        subject: { type: 'string', title: 'Subject', 'x-widget': 'pattern' },
        body: { type: 'string', title: 'Message', 'x-widget': 'multiline' },
        attach: { type: 'string', title: 'Attach', enum: ['none', 'document'], 'x-enumLabels': ['Nothing', 'The generated document'] },
      },
      required: ['to', 'subject', 'attach'],
    },
    defaults: { to: '{{customer.email}}', subject: 'Invoice {{invoice.number}}', body: 'Dear {{customer.name}},', attach: 'document' },
  },
  {
    type: 'print-queue', label: 'Print queue', category: 'output', description: 'Sends the PDF for printing and posting.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'queued', label: 'Queued', required: true }],
    configSchema: {
      type: 'object',
      properties: {
        queue: { type: 'string', title: 'Print queue', 'x-widget': 'mono' },
        envelope: { type: 'string', title: 'Envelope', enum: ['dl-window', 'c4'], 'x-enumLabels': ['DL window', 'C4 large'] },
        duplex: { type: 'boolean', title: 'Print double-sided' },
      },
      required: ['queue', 'envelope'],
    },
    defaults: { queue: '', envelope: 'dl-window', duplex: true },
  },
  {
    type: 'upload-sftp', label: 'Upload to SFTP', category: 'output', description: 'Puts the document on a partner’s SFTP server (simulated).',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'success', label: 'Success', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        host: { type: 'string', title: 'Host', 'x-widget': 'mono' },
        folder: { type: 'string', title: 'Folder', 'x-widget': 'mono' },
      },
      required: ['host', 'folder'],
    },
    defaults: { host: '', folder: '/in' },
  },
  {
    type: 'request-signature', label: 'Request e-signature', category: 'output', description: 'Asks people to sign a document (simulated).',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'submitted', label: 'Submitted', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        conn: { type: 'string', title: 'Signing provider' },
        document: { type: 'string', title: 'Document reference', 'x-widget': 'mono' },
        signers: { type: 'string', title: 'Signer emails' },
        order: { type: 'string', title: 'Signing order', enum: ['sequential', 'any'], 'x-enumLabels': ['Sequential', 'Any order'] },
        expires: { type: 'string', title: 'Expires after', enum: ['3d', '7d', '30d'], 'x-enumLabels': ['3 days', '7 days', '30 days'] },
      },
      required: ['conn', 'document', 'signers', 'order', 'expires'],
    },
    defaults: { conn: 'Qualified e-signature', document: 'agreement.pdf', signers: 'customer@example.com', order: 'sequential', expires: '7d' },
  },
  {
    type: 'assemble-pack', label: 'Assemble document pack', category: 'doc', description: 'Puts documents into one package (simulated).',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'success', label: 'Success', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        name: { type: 'string', title: 'Pack name' },
        files: { type: 'string', title: 'Files in order (one per line)', 'x-widget': 'multiline' },
        format: { type: 'string', title: 'Output format', enum: ['zip', 'pdf'], 'x-enumLabels': ['ZIP package', 'Combined PDF'] },
        filename: { type: 'string', title: 'Output file name', 'x-widget': 'mono' },
      },
      required: ['name', 'files', 'format', 'filename'],
    },
    defaults: { name: 'Agreement pack', files: 'agreement.pdf\nterms.pdf', format: 'zip', filename: 'agreement-pack.zip' },
  },
  {
    type: 'query-database', label: 'Query database', category: 'process', description: 'Reads data from a database connection.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'found', label: 'Found', required: true }, { id: 'not-found', label: 'Not found', required: false }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        connection: { type: 'string', title: 'Database connection', 'x-widget': 'database-connection' },
        sql: { type: 'string', title: 'SQL (one SELECT)', 'x-widget': 'sql' },
        parameters: { type: 'string', title: 'Parameters (one per line)', 'x-widget': 'multiline' },
        resultName: { type: 'string', title: 'Result name', 'x-widget': 'mono' },
        maxRows: { type: 'integer', title: 'Most rows to read' },
      },
      required: ['connection', 'sql', 'resultName'],
    },
    defaults: { connection: '', sql: 'SELECT name FROM customers WHERE id = @id', parameters: 'id = customer.id', resultName: 'db', maxRows: 1 },
  },
  {
    type: 'write-database', label: 'Write to database', category: 'output', description: 'Changes data in a database with one INSERT, UPDATE or DELETE.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'written', label: 'Written', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        connection: { type: 'string', title: 'Database connection', 'x-widget': 'database-connection', 'x-requires-writes': true },
        sql: { type: 'string', title: 'SQL (one INSERT, UPDATE or DELETE)', 'x-widget': 'sql' },
        parameters: { type: 'string', title: 'Parameters (one per line)', 'x-widget': 'multiline' },
        maxRows: { type: 'integer', title: 'Most rows to change' },
      },
      required: ['connection', 'sql'],
    },
    defaults: { connection: '', sql: 'UPDATE customers SET status = @status WHERE id = @id', parameters: 'status = customer.status\nid = customer.id', maxRows: 1 },
  },
  {
    type: 'send-sms', label: 'Send SMS', category: 'output', description: 'Sends ONE real SMS through an SMS connection an administrator switched on for workflows.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'sent', label: 'Sent', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        connection: { type: 'string', title: 'SMS connection', 'x-widget': 'sms-connection', 'x-requires-sending': true },
        to: { type: 'string', title: 'Recipient\'s number', maxLength: 100, 'x-widget': 'mono' },
        text: { type: 'string', title: 'Message', maxLength: 480, 'x-widget': 'multiline' },
      },
      required: ['connection', 'to', 'text'],
    },
    defaults: { connection: '', to: '{{customer.mobile}}', text: 'Dear {{customer.name}}, your statement is ready.' },
  },
  {
    type: 'fetch-api', label: 'Fetch from API', category: 'process', description: 'Reads data from an HTTP API connection.',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'found', label: 'Found', required: true }, { id: 'not-found', label: 'Not found', required: false }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: {
        connection: { type: 'string', title: 'API connection', 'x-widget': 'api-connection' },
        path: { type: 'string', title: 'Path', description: 'Use {{customer.number}} to put a value from the run data into the path.', 'x-widget': 'mono' },
        query: { type: 'string', title: 'Query (one per line)', 'x-widget': 'multiline' },
        resultName: { type: 'string', title: 'Result name', 'x-widget': 'mono' },
        maxResponseKB: { type: 'integer', title: 'Largest answer (KB)' },
        timeoutSeconds: { type: 'integer', title: 'Time limit (seconds)' },
      },
      required: ['connection', 'path', 'resultName'],
    },
    defaults: { connection: '', path: '/v1/customers/{{customer.number}}', query: '', resultName: 'api', maxResponseKB: 64, timeoutSeconds: 15 },
  },
  {
    type: 'deliver-api', label: 'Deliver via API', category: 'output', description: 'Posts the document to another system (simulated).',
    inputs: [{ id: 'in', label: 'In', required: true }],
    outputs: [{ id: 'delivered', label: 'Delivered', required: true }, { id: 'failed', label: 'Failed', required: false }],
    configSchema: {
      type: 'object',
      properties: { url: { type: 'string', title: 'Endpoint URL', 'x-widget': 'mono' } },
      required: ['url'],
    },
    defaults: { url: '' },
  },
]

const definition = {
  nodes: [
    { id: 'trigger', type: 'api-trigger', title: 'ERP webhook', position: { x: 0, y: 80 }, config: { path: '/hooks/invoices', auth: 'hmac-sha256', expectedSchema: JSON.stringify({ type: 'object', required: ['invoice'], properties: { invoice: { type: 'object', required: ['number'] } } }), samplePayload: '' } },
    { id: 'validate', type: 'validate', title: 'Validate invoice data', position: { x: 262.5, y: 80 }, config: { required: ['invoice.number'], types: [] } },
    { id: 'pdf', type: 'generate-pdf', title: 'Generate invoice PDF', position: { x: 520, y: 96 }, config: { templateId: TPL, templateVersion: 'latest-published', fileName: '{{invoice.number}}.pdf' } },
  ],
  edges: [
    { id: 'e1', source: 'trigger', sourcePort: 'out', target: 'validate', targetPort: 'in' },
    { id: 'e2', source: 'validate', sourcePort: 'valid', target: 'pdf', targetPort: 'in' },
  ],
}

const RUN = '33333333-3333-3333-3333-333333333333'

const step = (nodeId: string, title: string, sequence: number, outputPort: string, result: unknown = null) => ({
  nodeId, type: 'x', title, sequence, status: 'Succeeded', outputPort, attempt: 1, startedAt: '2026-12-15T10:31:00Z', completedAt: '2026-12-15T10:31:00.2Z',
  durationMs: 12, error: null, result, iteration: 0,
})

/** A finished test run of the draft (ADR 0047): three steps, one PDF that was not archived. */
const testExecution = {
  id: RUN, status: 'Succeeded', workflow: { id: WF, key: 'invoice-standard', version: 0, versionId: 'v1' }, templateVersions: {}, idempotencyKey: 'test:x',
  correlationId: 'c1', inputHash: 'h', submittedAt: '2026-12-15T10:31:00Z', submittedBy: 'u', startedAt: '2026-12-15T10:31:00Z', completedAt: '2026-12-15T10:31:00.7Z',
  attempt: 1, failureCode: null, failureMessage: null, isTest: true,
  steps: [
    step('trigger', 'ERP webhook', 1, 'out'),
    step('validate', 'Validate invoice data', 2, 'valid'),
    step('pdf', 'Generate invoice PDF', 3, 'success', { simulated: true, test: true, note: 'Test run: the email was not sent.' }),
  ],
  documents: [{ id: 'd1', nodeId: 'pdf', templateVersionId: 't2', fileName: 'INV-9.pdf', contentType: 'application/pdf', sizeBytes: 1200, sha256: 'ab', status: 'Generated', createdAt: '', archive: null, iteration: 0 }],
}

const issue = (over: Partial<WorkflowIssueDto>): WorkflowIssueDto => ({ severity: 'error', code: 'x', message: 'x', nodeId: null, edgeId: null, port: null, field: null, ...over })

interface Call {
  method: string
  url: string
  body: unknown
  ifMatch?: string
}

const extractFieldsType: NodeTypeDto = {
  type: 'ai-extract', label: 'Extract fields', category: 'ai', description: 'Reads values from the run\'s PDF or text file with an AI model on the bank\'s server or at an approved cloud provider.',
  inputs: [{ id: 'in', label: 'In', required: true }],
  outputs: [{ id: 'extracted', label: 'Extracted', required: true }, { id: 'needs-review', label: 'Needs review', required: false }, { id: 'failed', label: 'Failed', required: false }],
  configSchema: {
    type: 'object',
    properties: {
      connection: { type: 'string', title: 'AI connection', 'x-widget': 'ai-connection' },
      model: { type: 'string', title: 'Model', 'x-widget': 'ai-model' },
      source: { type: 'string', title: 'Document', enum: ['upload', 'attachment'], 'x-enumLabels': ['The uploaded file', 'An email attachment'] },
      attachment: { type: 'integer', title: 'Which attachment', minimum: 1, maximum: 20, 'x-showWhen': { field: 'source', equals: 'attachment' } },
      fields: { type: 'string', title: 'Fields (one per line)', 'x-widget': 'multiline' },
      resultName: { type: 'string', title: 'Result name', 'x-widget': 'mono' },
    },
    required: ['connection', 'model', 'source', 'fields', 'resultName'],
  },
  defaults: { connection: '', model: '', source: 'upload', attachment: 1, fields: 'invoiceNumber: text required\ninvoiceDate: date required\ntotal: number required', resultName: 'extracted' },
}

function mockApi(opts: { issues?: WorkflowIssueDto[]; publish?: 'ok' | 'invalid'; inactive?: boolean; extraTypes?: NodeTypeDto[]; testRun?: 'ok' | 'invalid' } = {}) {
  const calls: Call[] = []
  let active = !opts.inactive
  const json = (b: unknown, status = 200, headers: Record<string, string> = {}) => new Response(JSON.stringify(b), { status, headers: { 'Content-Type': 'application/json', ...headers } })
  const version = { versionId: 'v1', workflowId: WF, versionNumber: null, status: 'Draft', definition, contentHash: null, createdAt: '', createdBy: '', updatedAt: '', updatedBy: '', publishedAt: null, publishedBy: null }
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init: RequestInit = {}) => {
      const method = init.method ?? 'GET'
      const headers = Object.fromEntries(new Headers(init.headers).entries()) // lower-case names
      calls.push({ method, url, body: init.body ? JSON.parse(String(init.body)) : undefined, ifMatch: headers['if-match'] })
      if (url === '/api/health') return json({ status: 'Healthy', totalDurationMs: 1, checks: [] })
      if (url === '/api/v1/node-types') return json([...nodeTypes, ...(opts.extraTypes ?? [])])
      if (url === '/api/v1/database-connection-options') return json([{ key: 'core-db', name: 'Core DB', provider: 'SqlServer', allowsWrites: false }, { key: 'ledger', name: 'Ledger', provider: 'Oracle', allowsWrites: true }])
      if (url === '/api/v1/api-connection-options') return json([{ key: 'rates', name: 'Exchange rates', host: 'rates.example.test' }])
      if (url === '/api/v1/sms-connection-options') return json([{ key: 'notices', name: 'Customer notices', messageType: 'transactional', allowsSending: true }, { key: 'alerts', name: 'Card alerts', messageType: 'transactional', allowsSending: false }])
      if (url === `/api/v1/workflows/${WF}`) return json({ id: WF, key: 'invoice-standard', name: 'Invoice standard', description: null, createdAt: '', createdBy: '', latestPublishedVersion: null, draftVersionId: 'v1', isActive: active })
      if (url === `/api/v1/workflows/${WF}/deactivate` && method === 'POST') {
        active = false
        return json({ id: WF, isActive: false })
      }
      if (url === `/api/v1/workflows/${WF}/activate` && method === 'POST') {
        active = true
        return json({ id: WF, isActive: true })
      }
      if (url === `/api/v1/workflows/${WF}/draft` && method === 'GET') return json(version, 200, { ETag: '"w1"' })
      if (url === `/api/v1/workflows/${WF}/draft` && method === 'PUT') return json(version, 200, { ETag: '"w2"' })
      if (url === `/api/v1/workflows/${WF}/draft/validate`) {
        const issues = opts.issues ?? []
        return json({ valid: !issues.some((i) => i.severity === 'error'), issues })
      }
      if (url === `/api/v1/workflows/${WF}/test-runs` && method === 'POST')
        return opts.testRun === 'invalid'
          ? json({ title: 'Conflict', code: 'workflow.invalid', detail: "The workflow has 1 error(s), so it can't be tested.", issues: [issue({ nodeId: 'pdf', code: 'port.unconnected', message: "Connect 'Success' to the next step." })] }, 409)
          : json({ executionId: RUN, status: 'Queued', workflowKey: 'invoice-standard', workflowVersion: 0, correlationId: 'c1' }, 202)
      if (url === `/api/v1/executions/${RUN}`) return json(testExecution)
      if (url.startsWith(`/api/v1/executions/${RUN}/events`)) return json([])
      if (url.startsWith('/api/v1/executions?'))
        return json({ items: [{ id: RUN, status: 'Succeeded', workflowKey: 'invoice-standard', workflowVersion: 0, correlationId: 'c1', submittedAt: '2026-12-15T10:31:00Z', completedAt: '2026-12-15T10:31:01Z', attempt: 1, failureCode: null, failureMessage: null, isTest: true }], page: 1, pageSize: 15, total: 1 })
      if (url === `/api/v1/workflows/${WF}/draft/publish`) {
        return opts.publish === 'invalid'
          ? json({ title: 'Conflict', code: 'workflow.invalid', detail: 'The workflow has 1 error(s) and can\'t be published.', issues: [issue({ nodeId: 'pdf', code: 'template.not_published', message: "'Commercial invoice' has no published version yet." })] }, 409)
          : json({ ...version, status: 'Published', versionNumber: 1 }, 200, { ETag: '"p"' })
      }
      if (url.startsWith('/api/v1/templates?')) return json({ items: [{ id: TPL, key: 'INV-STD', name: 'Commercial invoice', documentType: 'Invoice', latestPublishedVersion: 2, hasDraft: false, updatedAt: '' }], page: 1, pageSize: 100, total: 1 })
      if (url === `/api/v1/templates/${TPL}/versions`) return json([{ versionId: 't2', versionNumber: 2, status: 'Published' }, { versionId: 't1', versionNumber: 1, status: 'Published' }])
      if (url === `/api/v1/templates/${TPL}`) return json({ id: TPL, draftVersionId: null })
      if (url === `/api/v1/templates/${TPL}/versions/t2`) return json({ dataSchema: { type: 'object', properties: { invoice: { type: 'object', properties: { number: { type: 'string' }, date: { type: 'string', format: 'date' } } } } }, sampleData: { invoice: { number: 'INV-9', date: '2026-11-02' }, order: { ref: 'A-1' } } })
      return json({ title: 'Not found' }, 404)
    }),
  )
  return calls
}

/**
 * Clicks a node card. A plain click event: React Flow selects nodes on click, while a full pointer sequence
 * (user.click) makes React Flow's drag handler read `event.view.document`, which jsdom's synthetic mousedown lacks.
 */
function selectNode(cardText: HTMLElement) {
  fireEvent.click(cardText)
}

async function open() {
  render(<RouterProvider router={createMemoryRouter(routes, { initialEntries: [`/workflows/${WF}`] })} />)
  await screen.findByRole('toolbar', { name: 'Workflow designer' })
}

describe('Workflow designer', { timeout: 20_000 }, () => {
  // Show a test run as it is; the step-by-step playback has its own tests (useTestReplay.test.tsx).
  beforeEach(() => {
    replaySettings.stepMs = 0
  })

  it('shows each node with its status from server validation, and per-node issues', async () => {
    mockApi({ issues: [issue({ nodeId: 'pdf', port: 'success', code: 'port.unconnected', message: "Connect 'Success' to the next step." }), issue({ severity: 'warning', nodeId: 'validate', port: 'invalid', message: 'Invalid records will end the run as Rejected.' })] })
    await open()

    await waitFor(() => expect(screen.getByLabelText(/^Generate invoice PDF, Generate PDF: Incomplete/)).toBeInTheDocument())
    expect(screen.getByLabelText(/^Validate invoice data, Validate data: Check/)).toBeInTheDocument()
    expect(screen.getByLabelText(/^ERP webhook, API submission: Configured/)).toBeInTheDocument()
    const issues = screen.getByRole('region', { name: 'Issues' })
    expect(within(issues).getByText("Connect 'Success' to the next step.")).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Publish/ })).toBeDisabled()
  })

  it('edits a step through its generated settings and saves the definition exactly, with If-Match', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()

    // Select the Validate step by clicking its card (see selectNode).
    selectNode(await screen.findByText('Validate invoice data'))
    const settings = screen.getByRole('region', { name: 'Step settings' })
    await user.click(within(settings).getAllByRole('button', { name: 'Add' })[0]!)
    // Field inputs offer suggestions (a datalist), so their role is combobox.
    const inputs = within(settings).getAllByRole('combobox', { name: /Required fields/ })
    await user.type(inputs[1]!, 'invoice.date')

    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const put = calls.find((c) => c.method === 'PUT')!
    expect(put.ifMatch).toBe('"w1"')
    const expected = structuredClone(definition)
    expected.nodes[1]!.config = { required: ['invoice.number', 'invoice.date'], types: [] }
    expect(put.body).toEqual({ definition: expected })

    // Edits are validated live (debounced), with the unsaved definition.
    await waitFor(() => expect(calls.filter((c) => c.url.endsWith('/draft/validate')).at(-1)?.body).toEqual({ definition: expected }))
  })

  it('offers published template versions and the template data model as field suggestions', async () => {
    mockApi()
    await open()

    selectNode(await screen.findByText('Generate invoice PDF'))
    const version = screen.getByLabelText('Template version *')
    await waitFor(() => expect(within(version).getByRole('option', { name: 'Version 1' })).toBeInTheDocument())
    expect(within(version).getByRole('option', { name: 'Latest published (currently v2)' })).toBeInTheDocument()
    expect(within(screen.getByLabelText('Template *')).getByRole('option', { name: 'Commercial invoice (INV-STD)' })).toBeInTheDocument()

    await waitFor(() => expect(document.querySelector('datalist option[value="invoice.date"]')).not.toBeNull())
  })

  it('filters the palette by search and collapses categories', async () => {
    mockApi()
    await open()
    const user = userEvent.setup()

    await user.type(screen.getByRole('searchbox', { name: 'Search steps' }), 'pdf')
    expect(screen.getByRole('button', { name: 'Add Generate PDF' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Add Validate data' })).not.toBeInTheDocument()
    await user.clear(screen.getByRole('searchbox', { name: 'Search steps' }))
    await user.type(screen.getByRole('searchbox', { name: 'Search steps' }), 'zzzz')
    expect(screen.getByText(/No steps match/)).toBeInTheDocument()
    await user.clear(screen.getByRole('searchbox', { name: 'Search steps' }))

    // Every category starts collapsed.
    expect(screen.queryByRole('button', { name: 'Add Validate data' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /^Processing/ }))
    expect(screen.getByRole('button', { name: 'Add Validate data' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /^Processing/ }))
    expect(screen.queryByRole('button', { name: 'Add Validate data' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))
    expect(screen.getByRole('button', { name: 'Add Generate PDF' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Collapse all' }))
    expect(screen.queryByRole('button', { name: 'Add Generate PDF' })).not.toBeInTheDocument()
  })

  it('lists the AI assistance steps as disabled previews that cannot be added', async () => {
    mockApi()
    await open()
    const user = userEvent.setup()

    expect(screen.queryByRole('button', { name: /Extract fields/ })).not.toBeInTheDocument() // starts collapsed
    await user.click(screen.getByRole('button', { name: /^AI assistance/ }))
    for (const label of ['Extract fields', 'Classify document', 'Draft text', 'Human review']) {
      expect(screen.getByRole('button', { name: `${label} (coming soon)` })).toBeDisabled()
    }
    expect(screen.queryByRole('button', { name: /^Add (Extract fields|Human review)/ })).not.toBeInTheDocument()

    await user.type(screen.getByRole('searchbox', { name: 'Search steps' }), 'classify')
    expect(screen.getByRole('button', { name: 'Classify document (coming soon)' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Draft text/ })).not.toBeInTheDocument()
  })

  it('offers Extract fields as a real AI step when the catalog has it, next to the remaining previews', async () => {
    mockApi({ extraTypes: [extractFieldsType] })
    await open()
    const user = userEvent.setup()

    const group = screen.getByTestId('ai-preview-group')
    expect(within(group).queryByText('Coming soon')).not.toBeInTheDocument() // one AI step is real now
    expect(within(group).getByText('(4)')).toBeInTheDocument() // Extract fields + three previews, never listed twice
    await user.click(screen.getByRole('button', { name: /^AI assistance/ }))
    expect(screen.queryByRole('button', { name: 'Extract fields (coming soon)' })).not.toBeInTheDocument()
    for (const label of ['Classify document', 'Draft text', 'Human review']) {
      expect(screen.getByRole('button', { name: `${label} (coming soon)` })).toBeDisabled()
    }

    await user.click(screen.getByRole('button', { name: 'Add Extract fields' }))
    expect(await screen.findByText('extract: (no model) · 3 fields')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Extract fields', level: 3 })).toBeInTheDocument()
    expect(screen.queryByLabelText('Which attachment')).not.toBeInTheDocument() // shown only for an email attachment
  })

  it('adds steps from the palette, also another input of a kind the workflow has', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    // ADR 0095: the workflow already starts with an API submission; another one, or any other kind of input, can be added.
    expect(screen.getByRole('button', { name: 'Add API submission' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Add Scheduled trigger' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Add Manual trigger' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Add SFTP folder' })).toBeEnabled() // real since ADR 0044
    expect(screen.getByRole('button', { name: 'Add ERP connector' })).toBeEnabled() // real since ADR 0096
    await user.click(screen.getByRole('button', { name: 'Add Validate data' }))
    expect(await screen.findByText('Validate data', { selector: '.truncate.text-\\[13px\\]' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Validate data', level: 3 })).toBeInTheDocument() // the new step is selected

    // Regression (seen in the browser): clicking another step while one is selected must select it, not clear the selection.
    selectNode(screen.getByText('Generate invoice PDF'))
    expect(await screen.findByRole('heading', { name: 'Generate PDF', level: 3 })).toBeInTheDocument()

    await user.keyboard('{Control>}z{/Control}')
    await user.keyboard('{Control>}y{/Control}')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.map((n) => n.id)).toEqual(['trigger', 'validate', 'pdf', 'validate-2'])
    expect(saved.nodes[3]).toMatchObject({ type: 'validate', title: 'Validate data', config: { required: [], types: [] } })
  })

  it('adds a second and third input of one kind, numbered so they can be told apart, and saves them (ADR 0095)', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))
    for (let i = 0; i < 3; i++) await user.click(screen.getByRole('button', { name: 'Add SFTP folder' }))

    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.slice(-3).map((n) => [n.id, n.type, n.title])).toEqual([
      ['sftp-folder', 'sftp-folder', 'SFTP folder'],
      ['sftp-folder-2', 'sftp-folder', 'SFTP folder 2'],
      ['sftp-folder-3', 'sftp-folder', 'SFTP folder 3'],
    ])
  })

  it('duplicates any step with its settings (button and Ctrl+D), an input step too', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()

    selectNode(await screen.findByText('ERP webhook'))
    await user.click(await screen.findByRole('button', { name: /Duplicate/ }))
    expect(await screen.findByText('ERP webhook copy', { selector: '.truncate.text-\\[13px\\]' })).toBeInTheDocument()

    selectNode(screen.getByText('Validate invoice data'))
    await user.click(await screen.findByRole('button', { name: /Duplicate/ }))
    expect(await screen.findByText('Validate invoice data copy', { selector: '.truncate.text-\\[13px\\]' })).toBeInTheDocument()

    selectNode(screen.getByText('Generate invoice PDF'))
    await screen.findByRole('heading', { name: 'Generate PDF', level: 3 })
    await user.keyboard('{Control>}d{/Control}')
    expect(await screen.findByText('Generate invoice PDF copy', { selector: '.truncate.text-\\[13px\\]' })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.map((n) => n.id)).toEqual(['trigger', 'validate', 'pdf', 'api-trigger', 'validate-2', 'generate-pdf'])
    expect(saved.nodes[3]!.config).toEqual(definition.nodes[0]!.config)
    expect(saved.nodes[4]!.config).toEqual(definition.nodes[1]!.config)
    expect(saved.nodes[5]!.config).toEqual(definition.nodes[2]!.config)
    expect(saved.edges).toEqual(definition.edges) // copies start unconnected
  })

  it('adds a Generate DOCX step with its Word defaults and an Editing choice', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Generate DOCX' }))

    expect(await screen.findByRole('heading', { name: 'Generate DOCX', level: 3 })).toBeInTheDocument()
    expect(screen.getByLabelText(/Editing/)).toHaveDisplayValue('Allow edits')
    expect(screen.getByRole('option', { name: 'Read only' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'generate-docx', config: { fileName: '{{invoice.number}}.docx', protect: 'allow' } })
  })

  it('adds a Generate HTML email step with a layout choice and a multi-line body', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Generate HTML email' }))

    expect(await screen.findByRole('heading', { name: 'Generate HTML email', level: 3 })).toBeInTheDocument()
    expect(screen.getByLabelText(/Email layout/)).toHaveDisplayValue('Invoice email')
    const body = screen.getByLabelText(/Body/)
    expect(body.tagName).toBe('TEXTAREA')
    await user.clear(body)
    await user.type(body, 'Line one{Enter}{Enter}Line two')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'generate-email', config: { layout: 'invoice', body: 'Line one\n\nLine two', darkMode: true } })
  })

  it('adds a Send email step with its defaults and an Attach choice', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Send email' }))

    expect(await screen.findByRole('heading', { name: 'Send email', level: 3 })).toBeInTheDocument()
    expect(screen.getByLabelText(/Attach/)).toHaveDisplayValue('The generated document')
    await user.selectOptions(screen.getByLabelText(/Attach/), 'none')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'send-email', config: { to: '{{customer.email}}', attach: 'none' } })
  })

  it('adds a Print queue step with its defaults, an Envelope choice and the double-sided switch', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Print queue' }))

    expect(await screen.findByRole('heading', { name: 'Print queue', level: 3 })).toBeInTheDocument()
    expect(screen.getByLabelText(/Envelope/)).toHaveDisplayValue('DL window')
    await user.type(screen.getByRole('textbox', { name: /Print queue/ }), 'cyprus-print-nightly')
    await user.selectOptions(screen.getByLabelText(/Envelope/), 'c4')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'print-queue', config: { queue: 'cyprus-print-nightly', envelope: 'c4', duplex: true } })
  })

  it('adds an Upload to SFTP step with a Host and a Folder', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Upload to SFTP' }))

    expect(await screen.findByRole('heading', { name: 'Upload to SFTP', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Folder/ })).toHaveValue('/in')
    await user.type(screen.getByRole('textbox', { name: /Host/ }), 'sftp.example.com')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'upload-sftp', config: { host: 'sftp.example.com', folder: '/in' } })
  })

  it('adds a Deliver via API step with an Endpoint URL', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Deliver via API' }))

    expect(await screen.findByRole('heading', { name: 'Deliver via API', level: 3 })).toBeInTheDocument()
    await user.type(screen.getByRole('textbox', { name: /Endpoint URL/ }), 'https://api.partner.com/documents')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'deliver-api', config: { url: 'https://api.partner.com/documents' } })
  })

  it('adds a Lookup / enrich data step with its defaults and saves them', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Lookup / enrich data' }))

    expect(await screen.findByRole('heading', { name: 'Lookup / enrich data', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Connection/ })).toHaveValue('Microsoft Dynamics 365')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'lookup-enrich', config: { key: 'customer.id', destination: 'customer.profile', missing: 'continue' } })
  })

  it('adds a Query database step with a connection choice, a SQL box, a summary and its three outputs', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Query database' }))

    expect(await screen.findByRole('heading', { name: 'Query database', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /SQL/ })).toHaveClass('font-mono')
    expect(screen.getByText('One SELECT only. Write values as @name and map them below. Use a read-only database login.')).toBeInTheDocument()
    for (const port of ['Found', 'Not found', 'Failed']) expect(screen.getByLabelText(`Query database: output ${port}`)).toBeInTheDocument()
    expect(screen.getByText('query: (no connection) → db')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'query-database', config: { resultName: 'db', maxRows: 1 } })
  })

  it('adds a Write to database step with a "changes data" marker, a summary, its SQL box and its Written and Failed outputs', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Write to database' }))

    expect(await screen.findByRole('heading', { name: 'Write to database', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /SQL/ })).toHaveClass('font-mono')
    expect(screen.queryByText('One SELECT only. Write values as @name and map them below. Use a read-only database login.')).not.toBeInTheDocument()
    for (const port of ['Written', 'Failed']) expect(screen.getByLabelText(`Write to database: output ${port}`)).toBeInTheDocument()
    expect(screen.getByText('write: (no connection)')).toBeInTheDocument()
    expect(screen.getByText('Changes data')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'write-database', config: { maxRows: 1 } })
  })

  it('the x-requires-writes flag reaches the connection select: the write step marks and warns, the query step does not', async () => {
    mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Write to database' }))
    expect(await screen.findByRole('heading', { name: 'Write to database', level: 3 })).toBeInTheDocument()
    const writeSelect = await screen.findByRole('combobox', { name: /Database connection/ })
    expect(await screen.findByRole('option', { name: 'Core DB (SQL Server), writes off' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Ledger (Oracle)' })).toBeInTheDocument()
    await user.selectOptions(writeSelect, 'core-db')
    expect(await screen.findByText(/Writes are switched off for this connection/)).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Add Query database' }))
    expect(await screen.findByRole('heading', { name: 'Query database', level: 3 })).toBeInTheDocument()
    const querySelect = await screen.findByRole('combobox', { name: /Database connection/ })
    await screen.findByRole('option', { name: 'Core DB (SQL Server)' })
    expect(screen.queryByRole('option', { name: /writes off/ })).not.toBeInTheDocument()
    await user.selectOptions(querySelect, 'core-db')
    expect(screen.queryByText(/Writes are switched off for this connection/)).not.toBeInTheDocument()
  })

  it('adds a Send SMS step with a "sends a message" marker, a summary, a message counter and its Sent and Failed outputs', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Send SMS' }))

    expect(await screen.findByRole('heading', { name: 'Send SMS', level: 3 })).toBeInTheDocument()
    for (const port of ['Sent', 'Failed']) expect(screen.getByLabelText(`Send SMS: output ${port}`)).toBeInTheDocument()
    expect(screen.getByText('sms: (no connection)')).toBeInTheDocument()
    expect(screen.getByText('Sends a message')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Recipient's number/ })).toHaveClass('font-mono')
    const message = screen.getByRole('textbox', { name: /Message/ })
    expect(screen.getByText('48 / 480')).toBeInTheDocument()
    await user.type(message, '!')
    expect(screen.getByText('49 / 480')).toBeInTheDocument()
    await user.selectOptions(await screen.findByRole('combobox', { name: /SMS connection/ }), 'notices')
    expect(await screen.findByText('sms: notices')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'send-sms', config: { connection: 'notices', to: '{{customer.mobile}}' } })
  })

  it('protect pdf shows the password field only for data passwords', async () => {
    mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))
    await user.click(screen.getByRole('button', { name: 'Add Protect PDF' }))

    expect(await screen.findByRole('heading', { name: 'Protect PDF', level: 3 })).toBeInTheDocument()
    expect(screen.getByLabelText('Protect PDF: output Success')).toBeInTheDocument()
    expect(screen.getByRole('spinbutton', { name: /Password length/ })).toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: /Password from the data/ })).not.toBeInTheDocument()

    await user.selectOptions(screen.getByRole('combobox', { name: /^Password(?! length)/ }), 'data')

    expect(await screen.findByRole('textbox', { name: /Password from the data/ })).toBeInTheDocument()
    expect(screen.queryByRole('spinbutton', { name: /Password length/ })).not.toBeInTheDocument()
  })

  it('the SMS message counter and hint describe the message box, and a paste over 480 is kept and flagged, not cut', async () => {
    mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))
    await user.click(screen.getByRole('button', { name: 'Add Send SMS' }))
    const message = await screen.findByRole('textbox', { name: /Message/ })
    expect(message).toHaveAccessibleDescription(/Up to 160 characters is one SMS.*48 \/ 480/)
    expect(screen.queryByText(/^Too long:/)).not.toBeInTheDocument()

    await user.clear(message)
    await user.click(message)
    await user.paste('x'.repeat(500))

    expect(message).toHaveValue('x'.repeat(500)) // nothing is silently cut: the server's limit decides
    expect(screen.getByText('500 / 480')).toBeInTheDocument()
    const tooLong = screen.getByText('Too long: at most 480 characters. Shorten the message before publishing.')
    expect(tooLong).toHaveAttribute('role', 'alert')
    expect(message).toHaveAccessibleDescription(/500 \/ 480/)
  })

  it('the x-requires-sending flag reaches the SMS connection select: a connection with sending off is marked and warned about', async () => {
    mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Send SMS' }))
    expect(await screen.findByRole('heading', { name: 'Send SMS', level: 3 })).toBeInTheDocument()
    const select = await screen.findByRole('combobox', { name: /SMS connection/ })
    expect(await screen.findByRole('option', { name: 'Card alerts (transactional), sending off' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Customer notices (transactional)' })).toBeInTheDocument()
    await user.selectOptions(select, 'alerts')
    expect(await screen.findByText(/Sending is switched off for this connection/)).toBeInTheDocument()
  })

  it('a message box of a step that does not send SMS has no counter', async () => {
    mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Query database' }))
    expect(await screen.findByRole('heading', { name: 'Query database', level: 3 })).toBeInTheDocument()
    expect(screen.queryByText(/^\d+ \/ 480$/)).not.toBeInTheDocument()
  })

  it('adds a Fetch from API step with a connection choice, its path help, a summary and its three outputs', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Fetch from API' }))

    expect(await screen.findByRole('heading', { name: 'Fetch from API', level: 3 })).toBeInTheDocument()
    for (const port of ['Found', 'Not found', 'Failed']) expect(screen.getByLabelText(`Fetch from API: output ${port}`)).toBeInTheDocument()
    expect(screen.getByText('fetch: (no connection) /v1/customers/{{customer.number}}')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Path/ })).toHaveClass('font-mono')
    expect(screen.getByText(/Use \{\{customer\.number\}\} to put a value/)).toBeInTheDocument()
    const select = await screen.findByRole('combobox', { name: /API connection/ })
    expect(await screen.findByRole('option', { name: 'Exchange rates (rates.example.test)' })).toBeInTheDocument()
    await user.selectOptions(select, 'rates')
    expect(await screen.findByText('fetch: rates /v1/customers/{{customer.number}}')).toBeInTheDocument()
    expect(calls.filter((c) => c.url === '/api/v1/api-connection-options')).toHaveLength(1)
  })

  it('adds a Deduplicate step with its defaults and saves them', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Deduplicate' }))

    expect(await screen.findByRole('heading', { name: 'Deduplicate', level: 3 })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'deduplicate', config: { key: 'invoice.number', scope: 'current-batch', retention: '30d', preview: 'unique' } })
  })

  it('adds a Parallel branches step with its two required outputs', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Parallel branches' }))

    expect(await screen.findByRole('heading', { name: 'Parallel branches', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Branch group name/ })).toHaveValue('Independent tasks')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'parallel-branches', config: { name: 'Independent tasks' } })
  })

  it('adds a Wait for branches step with a Branch A and a Branch B input', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Wait for branches' }))

    expect(await screen.findByRole('heading', { name: 'Wait for branches', level: 3 })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'wait-branches', config: { name: 'Both paths done' } })
  })

  it('adds a Wait for event step with its defaults and saves them', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Wait for event' }))

    expect(await screen.findByRole('heading', { name: 'Wait for event', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Event name/ })).toHaveValue('signature.completed')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'wait-event', config: { event: 'signature.completed', correlation: 'document.id', timeout: '7d', preview: 'received' } })
  })

  it('adds a Request e-signature step with its defaults and saves them', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Request e-signature' }))

    expect(await screen.findByRole('heading', { name: 'Request e-signature', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Document reference/ })).toHaveValue('agreement.pdf')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'request-signature', config: { conn: 'Qualified e-signature', document: 'agreement.pdf', signers: 'customer@example.com', order: 'sequential', expires: '7d' } })
  })

  it('adds an Assemble document pack step with its defaults and saves them', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Assemble document pack' }))

    expect(await screen.findByRole('heading', { name: 'Assemble document pack', level: 3 })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /Output file name/ })).toHaveValue('agreement-pack.zip')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'assemble-pack', config: { name: 'Agreement pack', format: 'zip', filename: 'agreement-pack.zip' } })
  })

  it('adds a Combine PDFs step with its defaults and a page order choice', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Combine PDFs' }))

    expect(await screen.findByRole('heading', { name: 'Combine PDFs', level: 3 })).toBeInTheDocument()
    expect(screen.getByLabelText(/Page order/)).toHaveDisplayValue('In the order generated')
    expect(screen.getByRole('option', { name: 'Last generated first' })).toBeInTheDocument()
    await user.selectOptions(screen.getByLabelText(/Page order/), 'reverse')
    await user.click(screen.getByRole('button', { name: /Save draft/ }))
    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true))
    const saved = (calls.find((c) => c.method === 'PUT')!.body as { definition: typeof definition }).definition
    expect(saved.nodes.at(-1)).toMatchObject({ type: 'combine-pdfs', config: { order: 'reverse', bookmarks: true, fileName: '{{invoice.number}}-pack.pdf' } })
  })

  it('runs a test of the draft as it is on screen, with the default input, and shows the steps, the outcome and the cards as they ran', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()

    const testRun = screen.getByRole('button', { name: /^Test run$/ })
    await waitFor(() => expect(testRun).toBeEnabled())
    // No trigger sample: the template's sample data is the input.
    await waitFor(() => expect((screen.getByLabelText('Test input') as HTMLTextAreaElement).value).toContain('INV-9'))
    await user.click(testRun)

    const post = await waitFor(() => {
      const c = calls.find((x) => x.method === 'POST' && x.url === `/api/v1/workflows/${WF}/test-runs`)
      expect(c).toBeDefined()
      return c!
    })
    const body = post.body as { definition: { nodes: { id: string }[] }; data: { invoice: { number: string } } }
    expect(body.definition.nodes.map((n) => n.id)).toEqual(['trigger', 'validate', 'pdf'])
    expect(body.data.invoice.number).toBe('INV-9')

    const steps = await screen.findByRole('list', { name: 'Test steps' })
    expect(within(steps).getByText('Done: left by Valid')).toBeInTheDocument()
    expect(within(steps).getByText('Test run: the email was not sent.')).toBeInTheDocument()
    const outcome = await screen.findByText('Test passed')
    expect(outcome.closest('[role="status"]')).toHaveTextContent('Nothing was sent, written or archived')
    expect(screen.getByText('INV-9.pdf')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Open the run/ })).toHaveAttribute('href', `/executions/${RUN}`)
    expect(screen.getByTestId('test-summary')).toHaveTextContent('Last test passed in 700 ms')
    expect(screen.getByLabelText(/^Generate invoice PDF, Generate PDF: .*test run: Succeeded$/)).toBeInTheDocument()
  })

  it('with a second input, still offers that kind and lets a test run choose where it starts (ADR 0055, ADR 0095)', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Expand all' }))

    await user.click(screen.getByRole('button', { name: 'Add Manual trigger' }))
    expect(screen.getByRole('button', { name: 'Add Manual trigger' })).toBeEnabled()

    await user.click(screen.getByRole('tab', { name: 'Test run' })) // opens the panel without starting a test
    const startFrom = await screen.findByRole('combobox', { name: 'Start from' })
    const manual = within(startFrom).getByRole('option', { name: 'Start from: Manual trigger' }) as HTMLOptionElement
    expect((startFrom as HTMLSelectElement).value).toBe('trigger') // the API submission by default
    await user.selectOptions(startFrom, manual)
    const testRun = screen.getByRole('button', { name: /^Test run$/ })
    await waitFor(() => expect(testRun).toBeEnabled())
    await user.click(testRun)

    const posts = await waitFor(() => {
      const found = calls.filter((x) => x.method === 'POST' && x.url === `/api/v1/workflows/${WF}/test-runs`)
      expect(found.length).toBeGreaterThan(0)
      return found
    })
    expect((posts.at(-1)!.body as { start?: string }).start).toBe(manual.value)
  })

  it('a test the server refuses as invalid shows its issues in the Validation tab', async () => {
    mockApi({ testRun: 'invalid' })
    await open()
    const user = userEvent.setup()

    const testRun = screen.getByRole('button', { name: /^Test run$/ })
    await waitFor(() => expect(testRun).toBeEnabled())
    await user.click(testRun)

    expect(await screen.findByRole('alert')).toHaveTextContent("can't be tested")
    expect(screen.getByRole('tab', { name: /Validation/ })).toHaveAttribute('aria-selected', 'true')
    expect(within(screen.getByRole('list', { name: 'Validation issues' })).getByText("Connect 'Success' to the next step.")).toBeInTheDocument()
  })

  it('does not start a test when the test input is not a JSON object', async () => {
    const calls = mockApi()
    await open()
    const user = userEvent.setup()

    const input = screen.getByLabelText('Test input')
    fireEvent.change(input, { target: { value: '[1, 2]' } })
    const testRun = screen.getByRole('button', { name: /^Test run$/ })
    await waitFor(() => expect(testRun).toBeEnabled())
    await user.click(testRun)

    expect(await screen.findByRole('alert')).toHaveTextContent('must be a JSON object')
    expect(calls.some((c) => c.url.endsWith('/test-runs'))).toBe(false)
  })

  it('disables the test while the draft has errors, and lists runs and test runs in Run history', async () => {
    mockApi({ issues: [issue({ nodeId: 'pdf', message: 'Choose a template.' })] })
    await open()
    const user = userEvent.setup()

    await waitFor(() => expect(screen.getByRole('button', { name: /^Test run$/ })).toHaveAttribute('title', 'Fix 1 error before running a test.'))
    expect(screen.getByRole('button', { name: /^Test run$/ })).toBeDisabled()

    await user.click(screen.getByRole('tab', { name: 'Run history' }))
    const row = (await screen.findByRole('link', { name: '33333333' })).closest('tr')!
    expect(row).toHaveTextContent('Test')
    expect(row).toHaveTextContent('Draft')
    expect(row).toHaveTextContent('Succeeded')
  })

  it('shows the server issues when publishing is refused', async () => {
    mockApi({ publish: 'invalid' })
    await open()
    const user = userEvent.setup()

    const publish = screen.getByRole('button', { name: /Publish/ })
    await waitFor(() => expect(publish).toBeEnabled())
    await user.click(publish)

    expect(await screen.findByRole('alert')).toHaveTextContent("can't be published")
    expect(within(screen.getByRole('region', { name: 'Issues' })).getByText(/has no published version yet/)).toBeInTheDocument()
  })

  it('deactivates the workflow only after confirming, then returns to the list', async () => {
    const calls = mockApi()
    const router = createMemoryRouter(routes, { initialEntries: [`/workflows/${WF}`] })
    render(<RouterProvider router={router} />)
    const toolbar = await screen.findByRole('toolbar', { name: 'Workflow designer' })
    const user = userEvent.setup()
    expect(within(toolbar).queryByText('Inactive')).not.toBeInTheDocument()

    await user.click(within(toolbar).getByRole('button', { name: /Deactivate/ }))
    const dialog = await screen.findByRole('dialog', { name: /Deactivate "Invoice standard"/ })
    expect(calls.some((c) => c.url.endsWith('/deactivate'))).toBe(false) // nothing until confirmed

    await user.click(within(dialog).getByRole('button', { name: 'Deactivate workflow' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/workflows'))
    expect(calls.some((c) => c.method === 'POST' && c.url === `/api/v1/workflows/${WF}/deactivate`)).toBe(true)
  })

  it('shows an inactive workflow as Inactive and activates it from the toolbar', async () => {
    const calls = mockApi({ inactive: true })
    await open()
    const user = userEvent.setup()
    const toolbar = screen.getByRole('toolbar', { name: 'Workflow designer' })
    expect(within(toolbar).getByText('Inactive')).toBeInTheDocument()
    expect(within(toolbar).queryByRole('button', { name: /Deactivate/ })).not.toBeInTheDocument()

    await user.click(within(toolbar).getByRole('button', { name: /Activate/ }))

    await waitFor(() => expect(within(screen.getByRole('toolbar', { name: 'Workflow designer' })).queryByText('Inactive')).not.toBeInTheDocument())
    expect(calls.some((c) => c.method === 'POST' && c.url === `/api/v1/workflows/${WF}/activate`)).toBe(true)
    expect(screen.getByRole('status')).toHaveTextContent("'invoice-standard' accepts runs again")
  })

  it('edits the API submission endpoint, authentication, schema and sample, with live checks', async () => {
    mockApi()
    await open()

    await screen.findByText('Validate invoice data')
    selectNode(screen.getByText('ERP webhook'))
    const settings = await screen.findByRole('region', { name: 'Step settings' })

    expect(within(settings).getByText(/Nothing is listening at this address/)).toHaveTextContent('POST /api/v1/workflows/invoice-standard/executions')
    fireEvent.change(within(settings).getByLabelText(/^Path/), { target: { value: '/hooks/d365/invoices' } })
    expect(within(settings).getByLabelText('Mock endpoint URL')).toHaveValue('https://mock.verso.local/hooks/d365/invoices')

    expect(within(settings).getByText(/X-Verso-Signature/)).toBeInTheDocument()
    fireEvent.change(within(settings).getByLabelText('Authentication method'), { target: { value: 'none' } })
    expect(within(settings).getByText(/Use only for local testing/)).toBeInTheDocument()

    const checks = within(settings).getByRole('list', { name: 'Checks' })
    expect(checks).toHaveTextContent('Schema is valid JSON')
    expect(checks).toHaveTextContent('No sample payload yet')

    const sample = within(settings).getByLabelText('Sample JSON payload')
    fireEvent.change(sample, { target: { value: '{ "invoice": {' } })
    expect(checks).toHaveTextContent('Sample isn’t valid JSON')
    fireEvent.change(sample, { target: { value: '{ "invoice": {} }' } })
    expect(checks).toHaveTextContent('Sample doesn’t match the schema: invoice.number is required but missing')

    // The referenced template's sample data can be loaded; it fits the schema.
    const load = within(settings).getByLabelText('Load sample data')
    await waitFor(() => expect(load).toBeEnabled())
    fireEvent.change(load, { target: { value: 'template' } })
    expect((sample as HTMLTextAreaElement).value).toContain('"INV-9"')
    expect(checks).toHaveTextContent('Sample matches the schema')

    // Field names in the sample are suggested in later steps.
    selectNode(screen.getByText('Validate invoice data'))
    await waitFor(() => expect(document.querySelector('datalist option[value="order.ref"]')).not.toBeNull())
  })
})
