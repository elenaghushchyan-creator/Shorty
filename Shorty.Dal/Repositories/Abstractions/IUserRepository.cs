using Shorty.Dal.Entities;

namespace Shorty.Dal.Repositories.Abstractions;

public interface IUserRepository<T>
{
    public Task<IEnumerable<T>> GetAllUsersAsync();
    public Task AddUserAsync(T user);
    public Task<bool> ExistsByUser(string userName, string email);
    public Task<UserEntity?> GetUserByEmailAsync(string email);
}
