// Files workspace schemas mirrored from the native /mcp tools/list contract (KF-41).
// Both transports execute ProjectFileMcpTools; regenerate after changing a tool's parameters.
export const projectFileTools = [
  {
    "name": "list_file_locations",
    "description": "List a project's file locations: host folders on the KanbanFlow server, Google Drive folders, and SharePoint or OneDrive folders. Each has its kind, name, whether it is connected, the account it signs in as, whether it is the default place to save, and connectUrl, the path a person opens in a browser to sign in to Google or Microsoft.",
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
    "name": "add_file_location",
    "description": "Add a file location to a project. kind HostFolder: a folder on the KanbanFlow server, named by name. kind GoogleDrive: a Google Drive folder by its link or id in folder (My Drive when empty). kind SharePoint or OneDrive: a folder by its sharing link in folder (the person's OneDrive when empty). Cloud locations then need a browser sign-in at their connectUrl. The first location becomes the default unless makeDefault is false.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "kind": {
          "description": "HostFolder, GoogleDrive, SharePoint or OneDrive.",
          "type": "string"
        },
        "name": {
          "description": "The location's name; for a host folder, its folder name.",
          "type": "string"
        },
        "folder": {
          "description": "Google Drive: the folder link or id. SharePoint or OneDrive: the folder's sharing link.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "makeDefault": {
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "actor": {
          "description": "Who made the change, for the project history (default mcp-agent).",
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "kind",
        "name"
      ]
    }
  },
  {
    "name": "update_file_location",
    "description": "Rename a cloud file location or make a location the default place to save copies and uploads (makeDefault true), or stop it being the default (false). A host folder keeps its folder name.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "locationId": {
          "type": "integer"
        },
        "name": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "makeDefault": {
          "type": [
            "boolean",
            "null"
          ],
          "default": null
        },
        "actor": {
          "description": "Who made the change, for the project history (default mcp-agent).",
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "locationId"
      ]
    }
  },
  {
    "name": "remove_file_location",
    "description": "Remove a file location from a project. Copies saved there stay where they are; the files only stop pointing at them. An upload copied there from another location points at its first copy again; an upload kept only there leaves the list.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "locationId": {
          "type": "integer"
        },
        "actor": {
          "description": "Who made the change, for the project history (default mcp-agent).",
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "locationId"
      ]
    }
  },
  {
    "name": "browse_file_location",
    "description": "List the folders and files in a file location, folders first. folder is a reference from an earlier listing (a subfolder path for a host folder, an item id for Google Drive, SharePoint or OneDrive); leave it empty for the location's own folder.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "locationId": {
          "type": "integer"
        },
        "folder": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "locationId"
      ]
    }
  },
  {
    "name": "list_project_files",
    "description": "List the files in a project's Files workspace, newest first: email attachments, Google Drive and Microsoft file links found in the project's mail or tasks, uploads and added web links. Each has its source (MailAttachment, GoogleLink, MicrosoftLink, WebLink, Upload), the email it came from, who shared it and when, its saved copy and location, and access (Available, NoAccess, Missing, Unknown). Filter by source and by query text in the title or sharer.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "source": {
          "description": "MailAttachment, GoogleLink, MicrosoftLink, WebLink or Upload.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "query": {
          "description": "Text to find in the title or who shared it.",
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
    "name": "get_project_file",
    "description": "Get one file of a project's Files workspace.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "fileId": {
          "type": "integer"
        }
      },
      "required": [
        "projectId",
        "fileId"
      ]
    }
  },
  {
    "name": "gather_project_files",
    "description": "Collect every attachment and Google or Microsoft file link in the project's mail, and the Google or Microsoft links on its tasks, into the Files workspace. A file shared twice is listed once, and running it again adds only what is new. New links are checked when a cloud location is connected.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        }
      },
      "required": [
        "projectId"
      ]
    }
  },
  {
    "name": "refresh_project_files",
    "description": "Check files' names, types and access again: one file (fileId), or every file of the project when fileId is empty. Cloud files are checked through a connected location of the project.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "fileId": {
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
    "name": "add_project_file_link",
    "description": "Add a link to a file or folder to the project's Files workspace by hand. A Google Drive or Docs link, or a SharePoint or OneDrive link, is recognized as one; any other https link is kept as a web link.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "url": {
          "type": "string"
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
        "projectId",
        "url"
      ]
    }
  },
  {
    "name": "save_project_file_copy",
    "description": "Save a copy of a workspace file into a file location (the project's default when locationId is empty). Google Docs, Sheets and Slides are exported to Word, Excel or PowerPoint, or to PDF with format pdf; an Office file in SharePoint or OneDrive can be saved as PDF the same way. Any other file, an upload included, is copied as it is.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "fileId": {
          "type": "integer"
        },
        "locationId": {
          "type": [
            "integer",
            "null"
          ],
          "default": null
        },
        "format": {
          "description": "office (default) or pdf.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "actor": {
          "description": "Who made the change, for the project history (default mcp-agent).",
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "projectId",
        "fileId"
      ]
    }
  },
  {
    "name": "upload_project_file",
    "description": "Upload a new file into a file location of the project (the default when locationId is empty). The content is base64, at most 20 MB here; larger files go through the REST upload or the Files view.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "fileName": {
          "type": "string"
        },
        "contentBase64": {
          "description": "The file's bytes as base64.",
          "type": "string"
        },
        "contentType": {
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "locationId": {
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
        "projectId",
        "fileName",
        "contentBase64"
      ]
    }
  },
  {
    "name": "link_project_file_to_task",
    "description": "Put a workspace file in a task's folder: a cloud or web file as a link, any other file as a stored attachment (at most 25 MB).",
    "inputSchema": {
      "type": "object",
      "properties": {
        "projectId": {
          "type": "integer"
        },
        "fileId": {
          "type": "integer"
        },
        "taskId": {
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
        "fileId",
        "taskId"
      ]
    }
  }
];

export const projectFileToolNames = new Set(projectFileTools.map(tool => tool.name));
