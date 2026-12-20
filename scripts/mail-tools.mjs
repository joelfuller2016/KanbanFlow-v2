// Mail schemas mirrored from the native /mcp tools/list contract (KF-37).
// Both transports execute MailMcpTools; regenerate after changing a tool's parameters.
export const mailTools = [
  {
    "name": "list_mail_accounts",
    "description": "List every mail account KanbanFlow reads, with its provider, connection state, last sync result, message count and the projects it is bound to. Bind one to a project with add_project_mail_account.",
    "inputSchema": {
      "type": "object",
      "properties": {}
    }
  },
  {
    "name": "get_mail_account",
    "description": "Get one mail account. connectGooglePath is the page a person opens in a browser to connect the account to Google; googleConfigured says whether this server has a Google client id and secret.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "accountId": {
          "description": "The mail account id (from list_mail_accounts).",
          "type": "integer"
        }
      },
      "required": [
        "accountId"
      ]
    }
  },
  {
    "name": "create_mail_account",
    "description": "Create a mail account without binding it to a project. provider is Gmail (default), ImportOnly, Microsoft365 or Imap. ownAddresses lists the owner's other addresses (aliases), which count as sent mail.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "address": {
          "description": "The mailbox address.",
          "type": "string"
        },
        "provider": {
          "description": "Gmail, ImportOnly, Microsoft365 or Imap. Default Gmail.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "displayName": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "ownAddresses": {
          "description": "Other addresses of the same owner, comma or line separated.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "address"
      ]
    }
  },
  {
    "name": "update_mail_account",
    "description": "Change a mail account's display name or own addresses. Omitted values stay; an empty ownAddresses clears them.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "accountId": {
          "type": "integer"
        },
        "displayName": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "ownAddresses": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "accountId"
      ]
    }
  },
  {
    "name": "delete_mail_account",
    "description": "Delete a mail account, its project bindings and its copies of mail. Emails no other account holds are deleted with their stored files. This cannot be undone.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "accountId": {
          "type": "integer"
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "accountId"
      ]
    }
  },
  {
    "name": "disconnect_mail_account",
    "description": "Forget a mail account's saved Google sign-in. Stored mail stays; sync stops until someone connects it again.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "accountId": {
          "type": "integer"
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "accountId"
      ]
    }
  },
  {
    "name": "list_project_mail_accounts",
    "description": "List the mail accounts bound to a project, with each binding's filters: labels, start date, participant filter, whether every email in the account belongs to the project, and whether it syncs.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "description": "The project id (from list_projects).",
          "type": "integer"
        }
      },
      "required": [
        "projectId"
      ]
    }
  },
  {
    "name": "add_project_mail_account",
    "description": "Bind a mail account to a project, by mailAccountId or by address (the account is created when missing). A project's mail is the account's mail on or after startDate, carrying one of labels when set, and involving one of participantFilter (addresses or @domains) when set.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "description": "The project id (from list_projects).",
          "type": "integer"
        },
        "mailAccountId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "address": {
          "description": "The mailbox address, when binding by address.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "provider": {
          "description": "Provider for a new account: Gmail (default), ImportOnly, Microsoft365 or Imap.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "displayName": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "ownAddresses": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "labels": {
          "description": "Gmail labels or folder names, comma separated, matched in any case (a comma in a label's name is written as a space); empty means all mail.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "startDate": {
          "description": "Only mail sent on or after this date belongs to the project.",
          "type": [
            "string",
            "null"
          ],
          "format": "date-time",
          "default": null
        },
        "participantFilter": {
          "description": "Addresses or @domains, comma separated; when set, only mail with a matching sender or recipient belongs to the project.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "allMailBelongsToProject": {
          "description": "Every email in this account belongs to this project.",
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "syncEnabled": {
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId"
      ]
    }
  },
  {
    "name": "update_project_mail_account",
    "description": "Change a project binding's filters. Omitted values stay; empty labels or participantFilter clear that filter; clearStartDate removes the start date.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "bindingId": {
          "type": "integer"
        },
        "labels": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "startDate": {
          "type": [
            "string",
            "null"
          ],
          "format": "date-time",
          "default": null
        },
        "clearStartDate": {
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "participantFilter": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "allMailBelongsToProject": {
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "syncEnabled": {
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "bindingId"
      ]
    }
  },
  {
    "name": "remove_project_mail_account",
    "description": "Unbind a mail account from a project. The account and its stored mail stay.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "bindingId": {
          "type": "integer"
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "bindingId"
      ]
    }
  },
  {
    "name": "sync_mail_account",
    "description": "Sync a connected Gmail account now. It only reads the mailbox: the first sync lists all mail, later syncs read Gmail's history. Returns how many emails were downloaded. Fails when a sync of the account is already running.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "accountId": {
          "type": "integer"
        }
      },
      "required": [
        "accountId"
      ]
    }
  },
  {
    "name": "import_project_mail_message",
    "description": "Import one email, given as its full RFC 822 source text, into a project's mailbox. accountAddress is the mailbox it came from; the account is created import-only and bound to the project when needed. Importing the same email again adds nothing.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "accountAddress": {
          "type": "string"
        },
        "rawEmail": {
          "description": "The complete email source (headers and body), as in an .eml file.",
          "type": "string"
        },
        "actor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "accountAddress",
        "rawEmail"
      ]
    }
  },
  {
    "name": "list_project_mail",
    "description": "List a project's emails, newest first: each email's sender, recipients, date, kind (Email, Meeting, FileShare, Notification), direction and snippet. Page with cursor = nextCursor. Filter by conversationId, kind, direction (Inbound or Outbound), accountId, query text and sentFrom/sentTo.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "description": "The project id (from list_projects).",
          "type": "integer"
        },
        "limit": {
          "description": "Page size, 1-200; default 50.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "cursor": {
          "description": "nextCursor from the previous page.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "conversationId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "kind": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "direction": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "accountId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "query": {
          "description": "Text to find in the subject, sender or snippet.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "sentFrom": {
          "type": [
            "string",
            "null"
          ],
          "format": "date-time",
          "default": null
        },
        "sentTo": {
          "type": [
            "string",
            "null"
          ],
          "format": "date-time",
          "default": null
        }
      },
      "required": [
        "projectId"
      ]
    }
  },
  {
    "name": "list_project_conversations",
    "description": "List the conversations holding a project's emails, most recent first, with participants and the latest email. Page with cursor = nextCursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "limit": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "cursor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId"
      ]
    }
  },
  {
    "name": "get_mail_message",
    "description": "Get one email in full: headers, text and sanitized HTML body, meeting or shared-file details, attachments with download paths, and the accounts that hold it.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "messageId": {
          "type": "integer"
        }
      },
      "required": [
        "messageId"
      ]
    }
  },
  {
    "name": "get_mail_conversation",
    "description": "Get a conversation's emails in date order. With projectId, only that project's emails are listed.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "conversationId": {
          "type": "integer"
        },
        "projectId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "conversationId"
      ]
    }
  },
  {
    "name": "get_mail_message_source",
    "description": "Get an email's original RFC 822 source as text, up to 5 MB, unchanged. Larger emails, and ones with 8-bit text in a character set other than UTF-8, fail with the REST path to download instead.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "messageId": {
          "type": "integer"
        }
      },
      "required": [
        "messageId"
      ]
    }
  }
];

export const mailToolNames = new Set(mailTools.map(tool => tool.name));
