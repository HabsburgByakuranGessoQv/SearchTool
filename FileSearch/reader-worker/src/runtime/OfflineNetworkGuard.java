import java.net.SocketPermission;
import java.net.NetPermission;
import java.io.FilePermission;
import java.security.Permission;

/** JDK 21 defense in depth; operating-system isolation is still required. */
@SuppressWarnings("removal")
public final class OfflineNetworkGuard extends SecurityManager {
    private final String localDrives;
    public OfflineNetworkGuard() {
        localDrives=System.getProperty("filesearch.local.drives","");
        if(localDrives.isEmpty() || !localDrives.matches("[A-Z]+"))throw new SecurityException("Local drive list is unavailable");
    }
    public static void requireInstalled() {
        if(!(System.getSecurityManager() instanceof OfflineNetworkGuard))
            throw new SecurityException("Offline reader guard is not installed");
    }
    @Override public void checkExec(String command) {
        throw new SecurityException("Reader subprocesses are disabled");
    }
    @Override public void checkPermission(Permission permission) {
        if(permission instanceof SocketPermission || permission instanceof NetPermission && permission.getName().equals("accessUnixDomainSocket") ||
           permission instanceof RuntimePermission && permission.getName().equals("setSecurityManager"))
            throw new SecurityException("Network access is disabled");
        if(permission instanceof FilePermission) {
            String path=permission.getName().replace('/','\\');
            boolean volume=path.regionMatches(true,0,"\\\\?\\Volume{",0,11);
            boolean drive=path.length()>=7 && path.startsWith("\\\\?\\") &&
                ((path.charAt(4)>='A' && path.charAt(4)<='Z') || (path.charAt(4)>='a' && path.charAt(4)<='z')) &&
                path.charAt(5)==':' && path.charAt(6)=='\\';
            if(path.startsWith("\\\\") && !volume && !drive)throw new SecurityException("Network or device path is disabled");
            int index=drive?4:0;
            if(path.length()>index+1 && path.charAt(index+1)==':' && Character.isLetter(path.charAt(index)) &&
               localDrives.indexOf(Character.toUpperCase(path.charAt(index)))<0)throw new SecurityException("Drive is not approved for this reader");
        }
    }
    @Override public void checkPermission(Permission permission,Object context) { checkPermission(permission); }
}
