// Mail schemas mirrored from the native /mcp tools/list contract (KF-37, KF-38, KF-39, KF-40, KF-43).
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
    "description": "Get one mail account. connectGooglePath and connectMicrosoftPath are the pages a person opens in a browser to connect the account to Google or to Microsoft 365; googleConfigured and microsoftConfigured say whether this server has that provider's client id and secret. An IMAP account's server settings are in account.imap; its password is never returned.",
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
    "description": "Change a mail account's display name, own addresses, or whether AI reads its mail (aiReadingEnabled). Omitted values stay; an empty ownAddresses clears them.",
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
        "aiReadingEnabled": {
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
    "description": "Forget a mail account's saved sign-in: its Google or Microsoft sign-in, or its IMAP password (the IMAP server settings stay). Stored mail stays; sync stops until someone connects it again.",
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
    "name": "set_mail_account_imap",
    "description": "Save an IMAP account's server settings and its password or app password, and make it an IMAP account. Omitted values stay; host, port and useSsl default to the preset for the address's domain (Gmail, Yahoo Mail, AOL, iCloud, Proton Mail Bridge) and username to the address. The password is stored encrypted and never returned; omit it to keep the saved one. Then sync with sync_mail_account, which checks the sign-in.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "accountId": {
          "description": "The mail account id (from list_mail_accounts).",
          "type": "integer"
        },
        "host": {
          "description": "The IMAP server, such as imap.example.com.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "port": {
          "description": "The IMAP port: 993 with SSL, 143 without.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "useSsl": {
          "description": "TLS from the start of the connection (port 993). Without it the connection must upgrade with STARTTLS, except to a server on this machine.",
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "username": {
          "description": "The IMAP username; default the mailbox address.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "password": {
          "description": "The password or app password. Omit to keep the saved one.",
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
    "name": "sync_mail_account",
    "description": "Sync a connected Gmail, Microsoft 365 or IMAP account now. It only reads the mailbox: the first sync lists all mail (Gmail) or the Inbox and Sent folders (Microsoft 365, IMAP); later syncs read only what changed. Returns how many emails were downloaded. Fails when a sync of the account is already running.",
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
    "description": "List a project's emails, newest first, each with its sender, recipients, date, kind (Email, Meeting, FileShare, Notification), direction, snippet and link state in the project (Verified, Suggested, None, Rejected). scope=project (default) lists the project's mail; scope=all lists every email in the project's accounts. Page with cursor = nextCursor. Filter by conversationId, kind, direction (Inbound or Outbound), accountId, query text, sentFrom/sentTo, linkState (verified, suggested, unlinked, rejected), participant (address or @domain), waitingOnReply, hasAttachments, taskId, personId and companyId (from list_people and list_companies).",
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
        },
        "scope": {
          "description": "project (default) or all.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "linkState": {
          "description": "verified, suggested, unlinked or rejected (rejected lists the marked mail from all of the project's mail, whatever the scope).",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "participant": {
          "description": "An address or @domain among the sender and recipients.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "waitingOnReply": {
          "description": "Only emails still waiting on a reply: the latest in their conversation, received, not a notice.",
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "hasAttachments": {
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "taskId": {
          "description": "Only emails linked to this task.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "personId": {
          "description": "Only emails this person sent or received (from list_people).",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "companyId": {
          "description": "Only emails any of this company's people sent or received (from list_companies).",
          "type": [
            "integer",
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
    "name": "list_project_conversations",
    "description": "List the conversations holding a project's emails, most recent first, with participants and the latest email. scope=project (default) or all. Page with cursor = nextCursor.",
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
        },
        "scope": {
          "description": "project (default) or all.",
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
    "description": "Get one email in full: headers, text and sanitized HTML body, meeting or shared-file details, attachments with download paths, and the accounts that hold it. With projectId, the result includes its link state in that project.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "messageId": {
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
        "messageId"
      ]
    }
  },
  {
    "name": "get_mail_conversation",
    "description": "Get a conversation's emails in date order. With projectId, only that project's emails are listed (scope=all lists every email of the conversation in the project's accounts).",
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
        },
        "scope": {
          "type": [
            "string",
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
    "name": "get_project_mail_timeline",
    "description": "Get the project timeline: one row per conversation, most recent first, with each email's date, direction, kind and sender. scope=project (default) or all; limit 1-500, default 100.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "scope": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "limit": {
          "type": [
            "integer",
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
    "name": "list_project_mail_participants",
    "description": "List the people who appear most in a project's mail (senders and recipients, the person behind a 'via' notice, never the mailbox owner), with how many emails each appears in.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "scope": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "limit": {
          "type": [
            "integer",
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
    "name": "list_task_mail",
    "description": "List the emails linked to a task, directly or through their conversation, newest first, with the total. Page with cursor = nextCursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "taskId": {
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
        }
      },
      "required": [
        "taskId"
      ]
    }
  },
  {
    "name": "link_project_mail",
    "description": "Link an email (messageId) or a whole conversation (conversationId) to the project, or to one of its tasks (taskId) or features (featureId). state is Verified (default) or Suggested; a suggestion should carry evidence and a 0-1 confidence. Linking again updates the same link. A Verified link, or any link with source User, clears an earlier rejection; a suggestion from a rule, the thread, AI or a tie is refused on mail marked not this project.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "messageId": {
          "type": [
            "integer",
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
        "taskId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "featureId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "state": {
          "description": "Verified (default) or Suggested.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "source": {
          "description": "User (default), Rule, Thread, Ai or Tie.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "confidence": {
          "type": [
            "number",
            "null"
          ],
          "default": null
        },
        "evidence": {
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
        "projectId"
      ]
    }
  },
  {
    "name": "list_project_mail_links",
    "description": "List a project's email links, optionally for one email (with its conversation's links), one conversation or one task.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "messageId": {
          "type": [
            "integer",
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
        "taskId": {
          "type": [
            "integer",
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
    "name": "remove_project_mail_link",
    "description": "Remove one email link (use list_project_mail_links for its id). Removing a rejection lets rules and suggestions apply again; removing a link AI suggested keeps that suggestion from coming back with a later reading of the email.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "linkId": {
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
        "linkId"
      ]
    }
  },
  {
    "name": "reject_project_mail",
    "description": "Mark an email (messageId) or a whole conversation (conversationId) as not belonging to the project: its links here are removed (for a conversation, its emails' own links too) and no rule or suggestion brings it back until the rejection is removed.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "messageId": {
          "type": [
            "integer",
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
    "name": "get_mail_insight",
    "description": "Get what AI read in an email: its summary, kind, importance, whether it needs a reply, the next step, people, companies, requests (who asked whom for what, by when), decisions, dates, files, and project and task suggestions with confidence and evidence. Status is Pending, Done or Failed.",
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
    "name": "read_mail_with_ai",
    "description": "Read one email with AI now, even if it was read before, and refresh its conversation's summary. Suggestions become suggested links in the projects whose accounts hold the email, never over a person's own decision.",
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
    "name": "get_conversation_insight",
    "description": "Get a conversation's AI summary: the summary, open questions and decisions.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "conversationId": {
          "type": "integer"
        }
      },
      "required": [
        "conversationId"
      ]
    }
  },
  {
    "name": "summarize_conversation_with_ai",
    "description": "Summarize a conversation with AI now.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "conversationId": {
          "type": "integer"
        }
      },
      "required": [
        "conversationId"
      ]
    }
  },
  {
    "name": "run_mail_ai",
    "description": "Read up to max waiting emails with AI now (default 10, at most 100), newest first. Emails of accounts with AI reading switched off are skipped.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "max": {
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
    "name": "get_mail_ai_prompt",
    "description": "Get the current instructions AI follows when it reads an email, with their version.",
    "inputSchema": {
      "type": "object",
      "properties": {}
    }
  },
  {
    "name": "update_mail_ai_prompt",
    "description": "Save new instructions for AI reading as the next version. Emails from the last 30 days that were read with an older version are read again.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "text": {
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
        "text"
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
