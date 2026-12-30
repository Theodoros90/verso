# Sample: write a payment reminder with AI

A template author describes a letter, an AI model writes a first version, and the author corrects it. Synthetic data only. See [ADR 0093](../adr/0093-write-with-ai-in-the-template-designer.md).

You need an active AI connection with **Allow Write with AI** switched on (Configuration, Connections). In Development the Worker can send the request to a model on your own machine instead ([extract-fields-demo.md](extract-fields-demo.md), steps 1 to 3), but the AI connection must still exist.

1. Create a document template and give it this sample data under **Edit JSON**, with a data model derived from it:

   ```json
   {
     "customer": { "name": "Example Trading Ltd" },
     "invoice": { "number": "INV-1001", "total": 119.00, "dueDate": "2026-12-01" }
   }
   ```

2. Choose **Write with AI** in the toolbar and type:

   > Second reminder that an invoice is overdue. They have 10 days to pay. Ask them to call if they have already paid.

3. Tick all four fields, choose the tone **Firm** and the length **Short**, then **Write**.
4. Check the text:
   - Red marks, such as `[Your Name]` or a field you didn't tick, must be fixed before you can insert.
   - Yellow marks are numbers, dates and addresses you didn't type. "10" isn't marked, because you did.
   - Read the rest too. Verso can't tell whether a sentence is true.
5. Choose **Insert**. The paragraphs are ordinary text elements, and one Undo removes them all. Save the draft and look at the preview.

For an email template the dialog also suggests a subject and a preview text. They replace yours only when you tick them.
