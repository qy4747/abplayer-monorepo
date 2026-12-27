using System;
using System.Collections.Generic;

namespace ABPlayer
{
    /// <summary>
    /// Protocol-agnostic directory navigation stack supporting opaque folder paths/IDs,
    /// pagination offsets/cursors, and saved scroll positions.
    /// </summary>
    internal sealed class CloudDriveBrowser
    {
        sealed class Location
        {
            public string Id = "/";
            public string Name = "";
            public int Page = 1;
            public CloudSort Sort;
            public float Scroll;
        }

        readonly Stack<Location> parents = new();
        Location here = new();

        public string DriveId { get; private set; } = "";
        public string DriveName { get; private set; } = "";
        public string CurrentId => here.Id;
        public int PageNumber => here.Page;
        public CloudSort Sort => here.Sort;
        public int Total { get; private set; }
        public int PageSize { get; private set; } = 100;
        public bool HasNext { get; private set; }
        public bool HasPrevious => here.Page > 1;
        public bool Truncated { get; private set; }
        public bool IsRoot => parents.Count == 0;

        public string Caption => IsRoot
            ? (string.IsNullOrEmpty(DriveName) ? "网盘" : DriveName)
            : parents.Count == 1
                ? (DriveName + "  /  " + here.Name)
                : (parents.Peek().Name + "  /  " + here.Name);

        public void Reset(string driveId, string driveName, string rootId)
        {
            DriveId = driveId ?? "";
            DriveName = string.IsNullOrEmpty(driveName) ? "网盘" : driveName;
            parents.Clear();
            here = new Location { Id = string.IsNullOrEmpty(rootId) ? "/" : rootId, Name = DriveName, Page = 1 };
            Total = 0;
            HasNext = false;
            Truncated = false;
        }

        public void EnsureDrive(string id, string name, string rootId)
        {
            if (string.Equals(DriveId, id, StringComparison.Ordinal)) DriveName = name;
            else Reset(id, name, rootId);
        }

        public bool ChangeSort(CloudSort sort)
        {
            if (here.Sort == sort) return false;
            here.Sort = sort;
            here.Page = 1;
            here.Scroll = 0f;
            HasNext = false;
            Truncated = false;
            return true;
        }

        public void Enter(string folderId, string folderName, float scroll)
        {
            if (string.IsNullOrEmpty(folderId)) return;
            here.Scroll = scroll;
            parents.Push(here);
            here = new Location { Id = folderId, Name = folderName ?? folderId, Sort = here.Sort };
            Total = 0;
            HasNext = false;
            Truncated = false;
        }

        public float Up()
        {
            if (parents.Count == 0) return 0f;
            here = parents.Pop();
            return here.Scroll;
        }

        public bool ChangePage(int delta)
        {
            if (delta < 0 && HasPrevious) { here.Page--; return true; }
            if (delta > 0 && HasNext) { here.Page++; return true; }
            return false;
        }

        public void ApplyPageMeta(int page, int total, int pageSize, bool hasNext, bool truncated)
        {
            here.Page = Math.Max(1, page);
            Total = Math.Max(0, total);
            PageSize = Math.Max(1, pageSize);
            HasNext = hasNext;
            Truncated = truncated;
        }
    }
}
