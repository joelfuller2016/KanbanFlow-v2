// File viewer schemas mirrored from the native /mcp tools/list contract (KF-42).
// Both transports execute FileViewerMcpTools; regenerate after changing a tool's parameters.
export const fileViewerTools = [
  {
    "name": "get_file_viewer_capabilities",
    "description": "List the viewers KanbanFlow opens files in (PDF, Word, spreadsheets and CSV, Markdown, images, text and code, video, and presentations as PDF), the file extensions each opens, every viewer library with its pinned version and license, the size above which the browser asks before loading a file, whether LibreOffice is installed for presentation conversion, and the file sources this server resolves.",
    "inputSchema": {
      "type": "object",
      "properties": {}
    }
  },
  {
    "name": "get_file_viewer",
    "description": "Tell which viewer opens one file inside KanbanFlow: a task attachment (attachmentId), an email attachment (mailAttachmentId, from get_mail_message) or an uploaded project docs asset (projectId and assetPath). Returns viewer (Pdf, Word, Spreadsheet, Markdown, Image, Text, Video, Presentation or Download), the highlight language for text, the library, size and largeFile flag, and the same-origin contentUrl, downloadUrl and pdfUrl a browser loads. Download means no viewer opens the type.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "attachmentId": {
          "description": "Task attachment id (from /api/tasks/{taskId}/attachments). Give this, or projectId and assetPath.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "projectId": {
          "description": "Project id of an uploaded docs asset; use with assetPath.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "assetPath": {
          "description": "Relative path of the docs asset, for example Documentation/plan.docx.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "mailAttachmentId": {
          "description": "Email attachment id (attachments[].id from get_mail_message).",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        }
      }
    }
  },
  {
    "name": "convert_file_to_pdf",
    "description": "Make the PDF form of a PDF or presentation (.pptx, .ppt, .ppsx, .pps, .odp): a task attachment (attachmentId), an email attachment (mailAttachmentId) or a docs asset (projectId and assetPath). Presentations are converted by LibreOffice on the server and cached by content, so a second call is quick. Returns the same-origin pdfUrl a browser opens. Fails when LibreOffice is not installed (see get_file_viewer_capabilities) or the file is another type.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "attachmentId": {
          "description": "Task attachment id. Give this, or projectId and assetPath.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "projectId": {
          "description": "Project id of an uploaded docs asset; use with assetPath.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "assetPath": {
          "description": "Relative path of the docs asset.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "mailAttachmentId": {
          "description": "Email attachment id (attachments[].id from get_mail_message).",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        }
      }
    }
  }
];

export const fileViewerToolNames = new Set(fileViewerTools.map(tool => tool.name));
