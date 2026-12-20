// People and companies schemas mirrored from the native /mcp tools/list contract (KF-39).
// Both transports execute MailDirectoryMcpTools; regenerate after changing a tool's parameters.
export const directoryTools = [
  {
    "name": "list_people",
    "description": "List the people in the mail directory, by name. Every sender and recipient address belongs to a person; status Suggested means sync made the person and nobody has confirmed them yet. Filter by query (name, alias, title, address or company), status (Suggested or Confirmed), companyId, or projectId (people in that project's mail or tied to it, with counts for that project). Page with cursor = nextCursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "query": {
          "description": "Text to find in the name, aliases, title, addresses or company.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "status": {
          "description": "Suggested or Confirmed.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "companyId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "projectId": {
          "description": "Only people in this project's mail or tied to it.",
          "type": [
            "integer",
            "null"
          ],
          "default": null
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
      }
    }
  },
  {
    "name": "get_person",
    "description": "Get one person: name, title, company, aliases, addresses (and whether each came from the mail or was set by a person: added, merged or split), which values a person saved (sync never overwrites those), email counts, the projects they appear in or are tied to, and possible duplicates to merge.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "personId": {
          "description": "The person id (from list_people).",
          "type": "integer"
        }
      },
      "required": [
        "personId"
      ]
    }
  },
  {
    "name": "create_person",
    "description": "Add a person to the directory, confirmed. Addresses must not belong to anyone yet (merge people instead). Without companyId, the company comes from the first work-domain address.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "name": {
          "type": "string"
        },
        "title": {
          "description": "Title or role.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "companyId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "aliases": {
          "description": "Other names the person goes by.",
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": [
              "string",
              "null"
            ]
          },
          "default": null
        },
        "addresses": {
          "description": "The person's email addresses.",
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": [
              "string",
              "null"
            ]
          },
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
        "name"
      ]
    }
  },
  {
    "name": "update_person",
    "description": "Rename a person, or change their title, company or aliases. Omitted values stay; an empty title clears it; clearCompany sets no company; aliases replace the list. Saving any change confirms the person (status Confirmed) unless status is given, and later syncs and AI runs never overwrite a saved value.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "personId": {
          "type": "integer"
        },
        "name": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "title": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "companyId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "clearCompany": {
          "description": "True to set no company.",
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "aliases": {
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": [
              "string",
              "null"
            ]
          },
          "default": null
        },
        "status": {
          "description": "Suggested or Confirmed. Pass Confirmed alone to confirm a suggested person.",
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
        "personId"
      ]
    }
  },
  {
    "name": "merge_people",
    "description": "Merge other people into this one: their addresses, emails, aliases and project ties move here, their names become aliases, and they are removed. Later syncs keep the merge.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "personId": {
          "description": "The person who stays.",
          "type": "integer"
        },
        "mergePersonIds": {
          "description": "The people to merge into them.",
          "type": "array",
          "items": {
            "type": "integer"
          }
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
        "personId",
        "mergePersonIds"
      ]
    }
  },
  {
    "name": "split_person",
    "description": "Split addresses off a person into a new, confirmed person, with the emails sent from or to those addresses. name defaults to the name those addresses used in the mail. Later syncs keep the split.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "personId": {
          "type": "integer"
        },
        "addresses": {
          "description": "Addresses of the person to move to the new person.",
          "type": "array",
          "items": {
            "type": "string"
          }
        },
        "name": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "title": {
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
        "personId",
        "addresses"
      ]
    }
  },
  {
    "name": "get_person_timeline",
    "description": "A person's emails, newest first, across every account and project: each email's summary, how the person appears on it (From, To or Cc, including notices sent for them), and the projects it belongs to. projects and accounts name the ids on the page. Filter by projectId or accountId; page with cursor = nextCursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "personId": {
          "type": "integer"
        },
        "projectId": {
          "type": [
            "integer",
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
        "limit": {
          "description": "Page size, 1-200; default 50.",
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
        "personId"
      ]
    }
  },
  {
    "name": "list_companies",
    "description": "List the companies in the mail directory, by name, with domains, people and email counts. Sync makes a Suggested company for each work domain; free-mail domains (gmail.com, outlook.com, yahoo.com and the like) never become one. Filter by query (name, alias or domain), status, or projectId. Page with cursor = nextCursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "query": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "status": {
          "description": "Suggested or Confirmed.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "projectId": {
          "description": "Only companies in this project's mail or tied to it.",
          "type": [
            "integer",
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
        },
        "cursor": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      }
    }
  },
  {
    "name": "get_company",
    "description": "Get one company: name, aliases, domains, its people with email counts, and the projects it appears in, is tied to, or that name it in their Company field.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "companyId": {
          "description": "The company id (from list_companies).",
          "type": "integer"
        }
      },
      "required": [
        "companyId"
      ]
    }
  },
  {
    "name": "create_company",
    "description": "Add a company, confirmed. A domain belongs to one company, and free-mail domains are refused. People with no company on these domains join it, and later mail from them does too.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "name": {
          "type": "string"
        },
        "aliases": {
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": [
              "string",
              "null"
            ]
          },
          "default": null
        },
        "domains": {
          "description": "Mail domains, such as example.edu. A domain covers its subdomains.",
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": [
              "string",
              "null"
            ]
          },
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
        "name"
      ]
    }
  },
  {
    "name": "update_company",
    "description": "Rename a company, or change its aliases or domains. Omitted values stay; aliases and domains replace their lists. Saving any change confirms the company unless status is given; sync never renames it after that.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "companyId": {
          "type": "integer"
        },
        "name": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "aliases": {
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": [
              "string",
              "null"
            ]
          },
          "default": null
        },
        "domains": {
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": [
              "string",
              "null"
            ]
          },
          "default": null
        },
        "status": {
          "description": "Suggested or Confirmed. Pass Confirmed alone to confirm a suggested company.",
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
        "companyId"
      ]
    }
  },
  {
    "name": "merge_companies",
    "description": "Merge other companies into this one: their domains, aliases, people and project ties move here, their names become aliases, and they are removed.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "companyId": {
          "description": "The company that stays.",
          "type": "integer"
        },
        "mergeCompanyIds": {
          "description": "The companies to merge into it.",
          "type": "array",
          "items": {
            "type": "integer"
          }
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
        "companyId",
        "mergeCompanyIds"
      ]
    }
  },
  {
    "name": "split_company",
    "description": "Split domains off a company into a new, confirmed company. People whose work addresses are all on those domains move with them, unless a person chose their company. An address is on the most specific of the company's domains that covers it, so the people of a subdomain the company keeps stay.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "companyId": {
          "type": "integer"
        },
        "domains": {
          "description": "Domains of the company to move to the new company.",
          "type": "array",
          "items": {
            "type": "string"
          }
        },
        "name": {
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
        "companyId",
        "domains"
      ]
    }
  },
  {
    "name": "get_company_timeline",
    "description": "A company's emails, newest first, across every account and project: the mail of all its people, with which of them appear on each email and how, and the projects each belongs to. Filter by projectId or accountId; page with cursor = nextCursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "companyId": {
          "type": "integer"
        },
        "projectId": {
          "type": [
            "integer",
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
        "companyId"
      ]
    }
  },
  {
    "name": "get_project_directory",
    "description": "The people and companies of a project: those in its mail with email counts (the first 100 of each, with totals), the people and companies tied to it, and its free-text Company matched to a directory company by name or alias (state Matched, Ambiguous, NotFound or None; the project's text is never changed).",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "description": "The project id (from list_projects).",
          "type": "integer"
        },
        "scope": {
          "description": "project (default: the project's mail) or all (every email in the project's accounts).",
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
    "name": "tie_to_project",
    "description": "Tie a person or a company to a project, so their new mail can be linked to it as suggested. Give personId or companyId.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "personId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "companyId": {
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
    "name": "untie_from_project",
    "description": "Remove a person's or company's tie to a project. Their mail and the directory stay.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "tieId": {
          "description": "The tie id (from get_project_directory).",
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
        "tieId"
      ]
    }
  },
  {
    "name": "list_mail_participants",
    "description": "The senders and recipients of up to 200 emails, with the person and company each is. match is Person, SuggestedNew (a person behind a notice that nobody or several people fit) or Automated (a no-reply or notification address with nobody behind it). A notice such as \"Name (via Google Sheets)\" keeps the notification address with the person behind it.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "messageIds": {
          "description": "Email ids (from list_project_mail).",
          "type": "array",
          "items": {
            "type": "integer"
          }
        }
      },
      "required": [
        "messageIds"
      ]
    }
  },
  {
    "name": "match_mail_directory",
    "description": "Match stored mail to people and companies now: every email, or one with messageId. Sync matches each new email as it arrives; run this for mail stored before, or after changing aliases. It is idempotent (a second run adds nothing) and never changes a value a person saved. Fails while another run is going.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "messageId": {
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
    "name": "get_directory_suggestions",
    "description": "What waits for review: counts of suggested people and companies, names behind notices that no single person fits (with the candidates), and project Company texts that no single company fits.",
    "inputSchema": {
      "type": "object",
      "properties": {}
    }
  }
];

export const directoryToolNames = new Set(directoryTools.map(tool => tool.name));
