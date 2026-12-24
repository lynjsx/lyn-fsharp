s/(^|[^A-Za-z0-9_.])(namespace|using|using static|global::) *Lyn([.;])/\1\2 LynServer\3/g
s/([^A-Za-z0-9_.\/"`-])Lyn\.(Admin|Auth|Cache|Cli|Compiler|Db|Env|Events|Http|Integration|Json|Mail|Queue|Runtime|Schedule|Service|Storage|Studio|Testing|Ui|Util)([^A-Za-z0-9_])/\1LynServer.\2\3/g
s/global:: LynServer/global::LynServer/g
s/\.lyncs/.lynfs/g
s/lyncs /lynfs /g
s/"lyncs"/"lynfs"/g
s/"lcs"/"lfs"/g
s/\.lcs([^A-Za-z])/.lfs\1/g
s/Lyn C#/Lyn F#/g
s/lyn-cs/lyn-fsharp/g
s/lyncs([_'"])/lynfs\1/g
s/"Lyn\.(Studio|Ui|Admin)\./"LynServer.\1./g
